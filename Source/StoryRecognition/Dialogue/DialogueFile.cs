using System;
using System.Collections.Generic;
using System.Linq;
using StoryRecognition.Generation;

namespace StoryRecognition.Dialogue
{
    /// <summary>One generated dialogue entry for a colonist.</summary>
    public class DialogueEntry
    {
        public string Colonist;   // the colonist's full name, as the LLM wrote it
        public string Line;       // what they say; "[N]" stands for the listener's name
        public string Reported;   // the same news retold by someone else
        public string Reply;      // the listener's answer
        public List<string> Sources = new List<string>();   // full log lines the line was written from
    }

    /// <summary>
    /// Reads generated_dialogue.txt: the LLM's answer as written, i.e. a JSON array of
    /// {"colonist","line","reported","reply","sources"} objects, usually wrapped in ```json
    /// fences, with later generations merged into the same array. "sources" holds the full
    /// log lines a line was written from (sipport maps the numbers the LLM cites to them);
    /// numbers, from an older or pool-less generation, are ignored. Pure logic, covered by
    /// unit tests.
    /// </summary>
    public static class DialogueFile
    {
        /// <summary>
        /// The entries in <paramref name="text"/>. Entries without a colonist or a line are
        /// skipped; a missing reported version or reply becomes "". Throws
        /// <see cref="FormatException"/> if there's no valid JSON array.
        /// </summary>
        public static List<DialogueEntry> Parse(string text)
        {
            int start = text.IndexOf('[');
            int end = text.LastIndexOf(']');

            if (start < 0 || end < start)
                throw new FormatException("No JSON array found in the dialogue file.");

            // Everything around the array (```json fences, stray text) is ignored
            if (!(JsonReader.Parse(text.Substring(start, end - start + 1)) is List<object> items))
                throw new FormatException("The dialogue file is not a JSON array.");

            var entries = new List<DialogueEntry>();

            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> fields))
                    continue;

                var entry = new DialogueEntry
                {
                    Colonist = Field(fields, "colonist").Trim(),
                    Line = Field(fields, "line"),
                    Reported = Field(fields, "reported"),
                    Reply = Field(fields, "reply"),
                    Sources = StringList(fields, "sources"),
                };

                if (entry.Colonist.Length > 0 && entry.Line.Length > 0)
                    entries.Add(entry);
            }

            return entries;
        }

        private static string Field(Dictionary<string, object> fields, string key) =>
            fields.TryGetValue(key, out object value) && value is string s ? s : "";

        /// <summary>The non-empty strings of an array field (other values are skipped).</summary>
        private static List<string> StringList(Dictionary<string, object> fields, string key)
        {
            var list = new List<string>();
            if (fields.TryGetValue(key, out object value) && value is List<object> items)
            {
                foreach (object item in items)
                {
                    if (item is string s && s.Trim().Length > 0 && !list.Contains(s))
                        list.Add(s);
                }
            }
            return list;
        }
    }

    /// <summary>
    /// The provenance file (dialogue_provenance.jsonl): one JSON line per spoken dialogue
    /// line, {"id":"S123","sources":[full log lines]}, read by sipport's reference channel
    /// (--provenance-path) to score a dialogue line through the events it was written from.
    /// </summary>
    public static class DialogueReference
    {
        /// <summary>
        /// Whether a line spoken in <paramref name="lineSession"/> is among the dialogue the
        /// reference channel reads in <paramref name="currentSession"/>: the lines of the last
        /// <paramref name="sessions"/> sessions, this one included.
        /// </summary>
        public static bool InWindow(int lineSession, int currentSession, int sessions) =>
            lineSession <= currentSession && lineSession > currentSession - Math.Max(1, sessions);
    }

    public static class DialogueProvenance
    {
        /// <summary>One line of the file, for the dialogue log line with this _ID_.</summary>
        public static string FormatLine(string id, IEnumerable<string> sources) =>
            "{\"id\":" + JsonWriter.Quote(id) + ",\"sources\":[" + string.Join(",", sources.Select(JsonWriter.Quote)) + "]}";

        /// <summary>
        /// The file's lines as _ID_ -> source logs. A later line for the same _ID_ wins (a
        /// retold line is written each time it's spoken); unreadable lines are skipped.
        /// </summary>
        public static Dictionary<string, List<string>> Parse(IEnumerable<string> lines)
        {
            var byId = new Dictionary<string, List<string>>();
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                object parsed;
                try { parsed = JsonReader.Parse(line); }
                catch (FormatException) { continue; }

                if (parsed is Dictionary<string, object> fields && fields.TryGetValue("id", out object id) && id is string key
                    && fields.TryGetValue("sources", out object value) && value is List<object> items)
                {
                    byId[key] = items.OfType<string>().Where(s => s.Trim().Length > 0).ToList();
                }
            }
            return byId;
        }
    }
}
