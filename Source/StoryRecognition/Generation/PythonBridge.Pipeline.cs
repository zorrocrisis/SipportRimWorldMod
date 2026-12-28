using RimWorld;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Verse;
using StoryRecognition.Dialogue;
using StoryRecognition.Sifting;

namespace StoryRecognition.Generation
{
    /// <summary>
    /// The one-key story pipeline (F1): both sifting channels -> final pool -> merge ->
    /// narrative -> dialogue. It chains the single steps in PythonBridge.cs.
    /// </summary>
    public partial class PythonBridge
    {
        private bool pipelineRunning;

        /// <summary>
        /// Coroutine wrapper for <see cref="RunStoryPipelineAsync"/>. Ignores the request
        /// if a pipeline run is already in progress.
        /// </summary>
        public IEnumerator StartStoryPipelineCoroutine()
        {
            if (pipelineRunning)
            {
                Messages.Message("[IGN_P] Story pipeline is already running.", MessageTypeDefOf.RejectInput, historical: false);
                yield break;
            }

            pipelineRunning = true;
            Task task = RunStoryPipelineAsync();

            while (!task.IsCompleted)
                yield return null;

            pipelineRunning = false;

            if (task.Exception != null)
                ModLog.Error("Pipeline", task.Exception.ToString());
        }

        /// <summary>
        /// The whole story pipeline in one go, equivalent to pressing F9, X, B, N and M in
        /// order. Both channels are asked for more logs than needed, then the final pool is
        /// composed here so that, after removing duplicates, it holds exactly
        /// total_log_count logs (reference_share of them from the reference channel).
        /// Stops at the first step that fails.
        /// </summary>
        public async Task RunStoryPipelineAsync()
        {
            // Event lines are buffered in memory; make sure the logs on disk are complete
            EventLogWriter.Flush();

            Stopwatch totalTimer = Stopwatch.StartNew();
            Stopwatch stepTimer = Stopwatch.StartNew();

            // Logs how long the step that just finished took, and starts timing the next one
            void StepDone(string step)
            {
                ModLog.Info("Pipeline", $"{step} took {stepTimer.Elapsed.TotalSeconds:F2}s");
                stepTimer.Restart();
            }

            try
            {
                Dictionary<string, string> parameters = await SiftingParameters.ReadAsync(ModPaths.SiftingParametersFilePath);
                (int total, int referenceQuota) = SiftingParameters.GetPipelineTargets(parameters);

                if (total == 0)
                {
                    FailPipeline("sifting (total_log_count is 0)");
                    return;
                }

                // Over-request: the anomaly channel may have to fill every slot (if the reference
                // channel overlaps it or comes up short), and reference pairs often share an event
                // or a reference line, so a pair can add fewer than two new logs.
                int anomalyRequest = total;
                int referencePairRequest = referenceQuota > 0 ? referenceQuota * 2 + 2 : 0;

                ModLog.Info("Pipeline", $"Target: {total} logs, {referenceQuota} from the reference channel. " +
                            $"Requesting {anomalyRequest} anomaly logs and {referencePairRequest} reference pairs.");

                // 1. Anomaly channel (also formats the raw event log, which the reference channel reads)
                ModLog.Info("Pipeline", "1/5 Anomaly channel...");
                ChannelResult anomaly = await RunPreprocessAndSelectAsync(ModPaths.LogFilePath, requestCount: anomalyRequest);
                if (anomaly == null)
                {
                    FailPipeline("anomaly channel");
                    return;
                }

                // 2. Reference channel
                StepDone("1/5 Anomaly channel");

                ModLog.Info("Pipeline", "2/5 Reference channel...");
                ChannelResult reference = new ChannelResult();

                // The dialogue of the last sessions, kept with the save; a save from before that
                // has none, so fall back to this session's own dialogue log
                string referenceDialogue = ModPaths.ReferenceDialogueFilePath;
                string referenceProvenance = ModPaths.ReferenceProvenanceFilePath;
                if (Current.Game.GetComponent<DialogueManager>().WriteReferenceDialogue(referenceDialogue, referenceProvenance) == 0)
                {
                    referenceDialogue = ModPaths.DialogueLogsFilePath;
                    referenceProvenance = ModPaths.DialogueProvenanceFilePath;
                }

                if (referencePairRequest > 0 && HasLines(referenceDialogue))
                {
                    reference = await RunReferenceSiftingAsync(ModPaths.FormattedEventLogsFilePath, referenceDialogue, referencePairRequest,
                        provenancePath: referenceProvenance);
                    if (reference == null)
                    {
                        FailPipeline("reference channel");
                        return;
                    }
                }
                else if (referencePairRequest > 0)
                {
                    ModLog.Warn("Pipeline", "No dialogue logs yet, the anomaly channel will fill the whole pool.");
                }

                StepDone("2/5 Reference channel");

                // Keep everything both channels returned, for inspection
                await WriteCandidatesAsync(ModPaths.AnomalyCandidatesFilePath,
                    $"# Anomaly channel: requested {anomalyRequest} logs, returned {anomaly.FullLogs.Count} (most anomalous first)",
                    FinalPoolComposer.RankByAnomaly(anomaly.ShortLogs, anomaly.FullLogs, anomaly.Counts), anomaly);
                await WriteCandidatesAsync(ModPaths.ReferenceCandidatesFilePath,
                    $"# Reference channel: requested {referencePairRequest} pairs, returned {reference.Pairs.Count} (lowest NCD first, event log then reference log)",
                    reference.Pairs.SelectMany(p => new[] { p.Event, p.Reference }).ToList(), reference);

                // Pick exactly `total` distinct logs from both channels
                (List<string> referenceLogs, List<string> anomalyLogs) =
                    FinalPoolComposer.Compose(reference.Pairs,
                        FinalPoolComposer.RankByAnomaly(anomaly.ShortLogs, anomaly.FullLogs, anomaly.Counts),
                        total, referenceQuota);

                int composedCount = referenceLogs.Count + anomalyLogs.Count;
                ModLog.Info("Pipeline", $"Final pool: {referenceLogs.Count} reference + {anomalyLogs.Count} anomaly = {composedCount} logs.");

                if (composedCount == 0)
                {
                    FailPipeline("sifting (both channels came back empty)");
                    return;
                }

                if (composedCount < total)
                {
                    ModLog.Warn("Pipeline", $"Only {composedCount} distinct logs available, fewer than total_log_count ({total}).");
                }

                await SiftingOutputWriter.WriteFinalFullLogsToFiles(referenceLogs, reference.ShortToFull, reference.Counts, reference.Visibility, ModPaths.ReferenceSiftingFullLogsFilePath);
                await SiftingOutputWriter.WriteFinalFullLogsToFiles(anomalyLogs, anomaly.ShortToFull, anomaly.Counts, anomaly.Visibility, ModPaths.SiftedFullLogsFilePath);

                // The cast block covers the characters of the whole final pool
                if (ModConfig.UseCastBlock)
                {
                    string castBlock = CastBuilder.BuildCastBlock(referenceLogs.Concat(anomalyLogs).ToList(), matchNames: true);
                    await SiftingOutputWriter.WriteCastBlockToFile(castBlock);
                    ModLog.Info("Pipeline", $"Cast block built: {castBlock}");
                }

                StepDone("Composing the final pool");

                // 3. The pool for the LLM: events sorted by time, and the earlier dialogue lines as
                //    memory, each with the events it was paired with and its own source logs
                ModLog.Info("Pipeline", "3/5 Writing the final pool...");
                var referenceSet = new HashSet<string>(referenceLogs);

                string Label(string full)
                {
                    ChannelResult channel = referenceSet.Contains(full) ? reference : anomaly;
                    string shortLog = channel.ShortToFull.FirstOrDefault(kvp => kvp.Value == full).Key;
                    int count = shortLog != null && channel.Counts.TryGetValue(shortLog, out int c) ? c : 0;
                    string visibility = shortLog != null && channel.Visibility.TryGetValue(shortLog, out string v) ? v : "UNKNOWN";
                    return $"{SiftingChannelsUtils.GetDescription(full)}[x{count}][{visibility}]";
                }

                Dictionary<string, List<string>> sourcesById = File.Exists(referenceProvenance)
                    ? DialogueProvenance.Parse(File.ReadAllLines(referenceProvenance))
                    : new Dictionary<string, List<string>>();

                FinalPool finalPool = FinalPoolComposer.BuildFinalPool(reference.Pairs, referenceLogs, anomalyLogs, Label, sourcesById);
                File.WriteAllText(ModPaths.FinalPoolFilePath, finalPool.ToJson());
                ModLog.Info("Pipeline", $"Final pool file: {finalPool.Events.Count} events, {finalPool.Memory.Count} earlier dialogue lines " +
                            $"({finalPool.Memory.Count(m => m.Sources.Count > 0)} with source logs).");

                // The same pool as one time-sorted text file, kept for inspection
                await Task.Run(() => SiftingChannelsUtils.SiftLogs(
                    ModPaths.ReferenceSiftingFullLogsFilePath,
                    ModPaths.SiftedFullLogsFilePath,
                    ModPaths.SiftingChannelsShortLogsFilePath,
                    SiftingChannelsUtils.SortOrder.OldestFirst));

                int mergedCount = File.ReadAllLines(ModPaths.SiftingChannelsShortLogsFilePath).Count(l => !string.IsNullOrWhiteSpace(l));
                if (mergedCount != composedCount)
                {
                    ModLog.Warn("Pipeline", $"Merge produced {mergedCount} logs, expected {composedCount}.");
                }

                if (finalPool.Events.Count + finalPool.Memory.Count != composedCount)
                {
                    ModLog.Warn("Pipeline", $"Final pool file has {finalPool.Events.Count + finalPool.Memory.Count} logs, expected {composedCount}.");
                }

                StepDone("3/5 Final pool");

                // 4. Narrative from the final pool (events, then the memory section)
                ModLog.Info("Pipeline", "4/5 Generating narrative...");
                if (!await RunGenerationAsync(ModPaths.FinalPoolFilePath, PythonMode.GenerateFromLogs, GenerationMode.Narrative))
                {
                    FailPipeline("narrative generation");
                    return;
                }

                StepDone("4/5 Narrative generation");

                // 5. Dialogue from the narrative, with the final pool as numbered source logs
                ModLog.Info("Pipeline", "5/5 Generating dialogue...");
                if (!await RunGenerationAsync(ModPaths.FinalPoolFilePath, PythonMode.GenerateFromNarrative, GenerationMode.Dialogue))
                {
                    FailPipeline("dialogue generation");
                    return;
                }

                StepDone("5/5 Dialogue generation");

                Messages.Message("[IGN_P] Story pipeline finished.", MessageTypeDefOf.PositiveEvent, historical: false);
            }
            catch (Exception ex)
            {
                ModLog.Error("Pipeline", $"Failed: {ex}");
                Messages.Message("[IGN_P] Story pipeline failed, see the log.", MessageTypeDefOf.NegativeEvent, historical: false);
            }
            finally
            {
                ModLog.Info("Pipeline", $"Total time: {totalTimer.Elapsed.TotalSeconds:F2}s");
            }
        }

        /// <summary>
        /// Writes a channel's candidate logs (with counts and visibility, in the given order)
        /// under a one-line header.
        /// </summary>
        private static async Task WriteCandidatesAsync(string path, string header, List<string> fullLogs, ChannelResult channel)
        {
            var lines = new List<string> { header };

            foreach (string fullLog in fullLogs)
            {
                string shortLog = channel.ShortToFull.FirstOrDefault(kvp => kvp.Value == fullLog).Key;
                int count = shortLog != null && channel.Counts.TryGetValue(shortLog, out int c) ? c : 0;
                string visibility = shortLog != null && channel.Visibility.TryGetValue(shortLog, out string v) ? v : "UNKNOWN";
                lines.Add($"{fullLog}[x{count}][{visibility}]");
            }

            await GeneralUtils.WriteAllLinesToFileAsync(path, lines);
        }

        private static void FailPipeline(string step)
        {
            ModLog.Error("Pipeline", $"Stopped: {step} failed.");
            Messages.Message($"[IGN_P] Story pipeline stopped: {step} failed.", MessageTypeDefOf.NegativeEvent, historical: false);
        }

        private static bool HasLines(string path) =>
            File.Exists(path) && File.ReadLines(path).Any(l => !string.IsNullOrWhiteSpace(l));
    }
}
