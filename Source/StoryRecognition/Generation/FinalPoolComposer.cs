using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using StoryRecognition.Sifting;

namespace StoryRecognition.Generation
{
    /// <summary>
    /// Builds the story pipeline's final log pool from what the two sifting channels
    /// returned. Pure logic (no game or file access), so it's covered by unit tests.
    /// </summary>
    public static class FinalPoolComposer
    {
        /// <summary>
        /// The anomaly channel's full logs, least frequent (most anomalous) first.
        /// <paramref name="shortLogs"/> and <paramref name="fullLogs"/> are parallel lists;
        /// <paramref name="counts"/> maps a short log to how often it occurred.
        /// </summary>
        public static List<string> RankByAnomaly(
            IReadOnlyList<string> shortLogs,
            IReadOnlyList<string> fullLogs,
            IReadOnlyDictionary<string, int> counts)
        {
            int Frequency(int i) =>
                i < shortLogs.Count && counts.TryGetValue(shortLogs[i], out int c) ? c : 0;

            return Enumerable.Range(0, fullLogs.Count)
                .OrderBy(Frequency)
                .ThenBy(i => i)     // among equally frequent logs, keep the earliest
                .Select(i => fullLogs[i])
                .ToList();
        }

        /// <summary>
        /// Picks up to <paramref name="total"/> distinct logs (same duplicate rule as the merge:
        /// same _ID_, or same line if it has no ID).
        /// 1. Reference pairs, lowest NCD first, until <paramref name="referenceQuota"/> is
        ///    reached. A pair is taken whole, skipping lines already picked; a pair that would
        ///    overshoot the quota is skipped in favour of a later one that fits.
        /// 2. Anomaly logs, most anomalous first, until <paramref name="total"/> is reached.
        /// 3. If still short, the remaining reference lines, ignoring the quota.
        /// </summary>
        public static (List<string> referenceLogs, List<string> anomalyLogs) Compose(
            IReadOnlyList<(string Event, string Reference)> referencePairs,
            IReadOnlyList<string> rankedAnomalyLogs,
            int total,
            int referenceQuota)
        {
            var picked = new HashSet<string>();
            var referenceLogs = new List<string>();
            var anomalyLogs = new List<string>();

            List<string> NewLines(params string[] lines) =>
                lines.Where(l => !string.IsNullOrWhiteSpace(l))
                     .GroupBy(SiftingChannelsUtils.GetDedupKey).Select(g => g.First())
                     .Where(l => !picked.Contains(SiftingChannelsUtils.GetDedupKey(l)))
                     .ToList();

            void Take(List<string> target, string line)
            {
                picked.Add(SiftingChannelsUtils.GetDedupKey(line));
                target.Add(line);
            }

            // 1. Reference channel, up to its quota
            referenceQuota = Math.Min(referenceQuota, total);
            foreach (var pair in referencePairs)
            {
                if (referenceLogs.Count >= referenceQuota)
                    break;

                List<string> newLines = NewLines(pair.Event, pair.Reference);
                if (newLines.Count == 0 || referenceLogs.Count + newLines.Count > referenceQuota)
                    continue;

                foreach (string line in newLines)
                    Take(referenceLogs, line);
            }

            // 2. Anomaly channel fills the rest
            foreach (string line in rankedAnomalyLogs)
            {
                if (referenceLogs.Count + anomalyLogs.Count >= total)
                    break;

                if (NewLines(line).Count == 1)
                    Take(anomalyLogs, line);
            }

            // 3. Not enough anomaly logs: top up with leftover reference lines
            foreach (var pair in referencePairs)
            {
                foreach (string line in NewLines(pair.Event, pair.Reference))
                {
                    if (referenceLogs.Count + anomalyLogs.Count >= total)
                        return (referenceLogs, anomalyLogs);

                    Take(referenceLogs, line);
                }
            }

            return (referenceLogs, anomalyLogs);
        }

        /// <summary>
        /// Splits a composed pool into this session's events and the memory (the earlier
        /// dialogue lines, i.e. lines that came from the reference side of a pair), for
        /// final_pool.json. Picks nothing new: the pool is exactly what Compose returned.
        /// Both lists are sorted by timestamp, keeping Compose's order on ties (the order the
        /// merge used). Each memory line's related events are the events of its pairs that are
        /// in the pool, in pair order (lowest NCD first); its sources come from the provenance
        /// file, by _ID_. <paramref name="label"/> gives an event's "description[xN][V]" label.
        /// </summary>
        public static FinalPool BuildFinalPool(
            IReadOnlyList<(string Event, string Reference)> referencePairs,
            IReadOnlyList<string> referenceLogs,
            IReadOnlyList<string> anomalyLogs,
            Func<string, string> label,
            IReadOnlyDictionary<string, List<string>> sourcesById = null)
        {
            string Key(string line) => SiftingChannelsUtils.GetDedupKey(line);

            var dialogueKeys = new HashSet<string>(referencePairs.Select(p => p.Reference)
                .Where(l => !string.IsNullOrWhiteSpace(l)).Select(Key));

            List<string> picked = referenceLogs.Concat(anomalyLogs).ToList();
            List<string> SortedByTime(IEnumerable<string> lines) =>
                lines.OrderBy(SiftingChannelsUtils.GetTimestampOrMax).ToList();   // OrderBy is stable

            List<string> events = SortedByTime(picked.Where(l => !dialogueKeys.Contains(Key(l))));
            List<string> memory = SortedByTime(picked.Where(l => dialogueKeys.Contains(Key(l))));

            var eventByKey = new Dictionary<string, string>();
            foreach (string e in events)
                if (!eventByKey.ContainsKey(Key(e)))
                    eventByKey[Key(e)] = e;

            var pool = new FinalPool();
            pool.Events.AddRange(events.Select(e => new FinalPool.Event { Full = e, Label = label(e) }));

            foreach (string m in memory)
            {
                var related = new List<string>();
                foreach (var pair in referencePairs)
                {
                    if (string.IsNullOrWhiteSpace(pair.Reference) || string.IsNullOrWhiteSpace(pair.Event) || Key(pair.Reference) != Key(m))
                        continue;
                    if (eventByKey.TryGetValue(Key(pair.Event), out string e) && !related.Contains(e))
                        related.Add(e);
                }

                List<string> sources = sourcesById != null && sourcesById.TryGetValue(Key(m), out List<string> s) ? s : new List<string>();

                pool.Memory.Add(new FinalPool.MemoryLine
                {
                    Full = m,
                    Label = SiftingChannelsUtils.GetDescription(m),
                    Related = related,
                    Sources = new List<string>(sources),
                });
            }

            return pool;
        }
    }

    /// <summary>
    /// The final log pool as sipport reads it (final_pool.json, see the Python module's
    /// pool_input.py): this session's events and the memory section.
    /// </summary>
    public class FinalPool
    {
        public class Event
        {
            public string Full;    // the full log line
            public string Label;   // "description[xN][V|NV]", what the LLM sees
        }

        public class MemoryLine
        {
            public string Full;                          // the full dialogue log line
            public string Label;                         // its description ("Norbert said '...'")
            public List<string> Related = new List<string>();   // full lines of the events it was paired with
            public List<string> Sources = new List<string>();   // full lines it was itself written from
        }

        public List<Event> Events = new List<Event>();
        public List<MemoryLine> Memory = new List<MemoryLine>();

        public string ToJson()
        {
            var sb = new StringBuilder("{\n  \"events\": [");
            for (int i = 0; i < Events.Count; i++)
            {
                sb.Append(i == 0 ? "\n" : ",\n");
                sb.Append("    {\"full\": ").Append(JsonWriter.Quote(Events[i].Full))
                  .Append(", \"label\": ").Append(JsonWriter.Quote(Events[i].Label)).Append('}');
            }
            sb.Append(Events.Count > 0 ? "\n  ],\n  \"memory\": [" : "],\n  \"memory\": [");
            for (int i = 0; i < Memory.Count; i++)
            {
                MemoryLine m = Memory[i];
                sb.Append(i == 0 ? "\n" : ",\n");
                sb.Append("    {\"full\": ").Append(JsonWriter.Quote(m.Full))
                  .Append(", \"label\": ").Append(JsonWriter.Quote(m.Label))
                  .Append(",\n     \"related\": ").Append(JsonWriter.StringArray(m.Related))
                  .Append(",\n     \"sources\": ").Append(JsonWriter.StringArray(m.Sources)).Append('}');
            }
            sb.Append(Memory.Count > 0 ? "\n  ]\n}\n" : "]\n}\n");
            return sb.ToString();
        }
    }
}
