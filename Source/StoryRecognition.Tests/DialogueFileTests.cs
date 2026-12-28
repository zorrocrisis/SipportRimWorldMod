using System;
using StoryRecognition.Dialogue;
using Xunit;

namespace StoryRecognition.Tests
{
    public class DialogueFileTests
    {
        private const string Entry1 =
            "{ \"colonist\": \"Tico Petersen\", \"line\": \"[N], did you see that wolf?\", " +
            "\"reported\": \"Tico said he saw a wolf.\", \"reply\": \"Yeah, it kept its distance.\" }";

        private const string Entry2 =
            "{ \"colonist\": \"Lidia Schmitt\", \"line\": \"[N], my shot dropped that walrus.\", " +
            "\"reported\": \"Stench said she dropped a walrus.\", \"reply\": \"Nice shot.\" }";

        [Fact]
        public void Reads_a_fenced_llm_answer()
        {
            var entries = DialogueFile.Parse("```json\n[\n  " + Entry1 + "\n]\n```");

            var e = Assert.Single(entries);
            Assert.Equal("Tico Petersen", e.Colonist);
            Assert.Equal("[N], did you see that wolf?", e.Line);
            Assert.Equal("Tico said he saw a wolf.", e.Reported);
            Assert.Equal("Yeah, it kept its distance.", e.Reply);
        }

        [Fact]
        public void Reads_generations_merged_into_one_array()
        {
            // What GeneralUtils.AppendJsonArrayAsync leaves after a second generation
            string merged = "```json\n[\n  " + Entry1 + "\n,\r\n\n  " + Entry2 + "\n]\n```\r\n";

            var entries = DialogueFile.Parse(merged);

            Assert.Equal(new[] { "Tico Petersen", "Lidia Schmitt" }, entries.ConvertAll(e => e.Colonist));
        }

        [Fact]
        public void Quotes_inside_a_line_are_kept()
        {
            // The old regex reader cut the line at the first inner quote
            var e = Assert.Single(DialogueFile.Parse(
                "[{\"colonist\":\"Tico Petersen\",\"line\":\"[N], he yelled \\\"run!\\\" and ran.\",\"reported\":\"r\",\"reply\":\"ok\"}]"));

            Assert.Equal("[N], he yelled \"run!\" and ran.", e.Line);
        }

        [Fact]
        public void Field_order_does_not_matter_and_missing_optional_fields_are_empty()
        {
            var e = Assert.Single(DialogueFile.Parse("[{\"line\":\"[N], hi.\",\"colonist\":\" Tico Petersen \"}]"));

            Assert.Equal("Tico Petersen", e.Colonist);   // trimmed
            Assert.Equal("", e.Reported);
            Assert.Equal("", e.Reply);
        }

        [Fact]
        public void Entries_without_a_colonist_or_line_are_skipped()
        {
            var entries = DialogueFile.Parse("[{\"line\":\"no speaker\"}, {\"colonist\":\"Tico\"}, \"text\", " + Entry2 + "]");

            Assert.Equal("Lidia Schmitt", Assert.Single(entries).Colonist);
        }

        [Theory]
        [InlineData("")]
        [InlineData("Sorry, I can't help with that.")]
        [InlineData("```json\n[ { \"colonist\": \"Tico\", \"line\": \"cut off")]
        [InlineData("[ {\"colonist\": \"Tico\", \"line\": \"x\" ]")]
        public void Rejects_text_without_a_valid_array(string text)
        {
            Assert.Throws<FormatException>(() => DialogueFile.Parse(text));
        }

        [Fact]
        public void Reads_source_log_lines()
        {
            var e = Assert.Single(DialogueFile.Parse(
                "[{\"colonist\":\"Tico\",\"line\":\"[N], hi.\",\"cited\":[1,2],\"sources\":[\"V._JOB_ID_J1_FullInfo_a\",\"\",\"V._JOB_ID_J1_FullInfo_a\",\"NV._BL_ID_B2_FullInfo_b\"]}]"));

            // Empty and repeated lines are dropped
            Assert.Equal(new[] { "V._JOB_ID_J1_FullInfo_a", "NV._BL_ID_B2_FullInfo_b" }, e.Sources);
        }

        [Fact]
        public void Source_numbers_and_missing_sources_give_an_empty_list()
        {
            var entries = DialogueFile.Parse("[{\"colonist\":\"Tico\",\"line\":\"a\",\"sources\":[1,4]}, " + Entry2 + "]");

            Assert.All(entries, e => Assert.Empty(e.Sources));
        }

        [Fact]
        public void Provenance_line_is_valid_json_with_escapes()
        {
            string line = DialogueProvenance.FormatLine("S123", new[] { "Tico said 'a \"b\"'", "back\\slash\nnew" });

            Assert.Equal("{\"id\":\"S123\",\"sources\":[\"Tico said 'a \\\"b\\\"'\",\"back\\\\slash\\nnew\"]}", line);

            var parsed = (System.Collections.Generic.Dictionary<string, object>)StoryRecognition.Generation.JsonReader.Parse(line);
            Assert.Equal("S123", parsed["id"]);
            Assert.Equal(new object[] { "Tico said 'a \"b\"'", "back\\slash\nnew" },
                         (System.Collections.Generic.List<object>)parsed["sources"]);
        }

        [Fact]
        public void Provenance_file_later_line_wins_and_bad_lines_are_skipped()
        {
            var byId = DialogueProvenance.Parse(new[]
            {
                DialogueProvenance.FormatLine("S1", new[] { "a" }),
                "not json",
                "",
                DialogueProvenance.FormatLine("S2", new[] { "b", " " }),
                DialogueProvenance.FormatLine("S1", new[] { "c" }),
            });

            Assert.Equal(new[] { "c" }, byId["S1"]);
            Assert.Equal(new[] { "b" }, byId["S2"]);
        }

        [Theory]
        [InlineData(5, 5, 2, true)]    // this session
        [InlineData(4, 5, 2, true)]    // the previous one
        [InlineData(3, 5, 2, false)]   // two back: too old with 2 sessions
        [InlineData(3, 5, 3, true)]
        [InlineData(6, 5, 2, false)]   // a later session (an older save loaded again)
        [InlineData(4, 5, 1, false)]   // 1 session: this one only
        [InlineData(5, 5, 0, true)]    // below 1 counts as 1
        public void Reference_window_covers_the_last_sessions(int lineSession, int current, int sessions, bool expected)
        {
            Assert.Equal(expected, DialogueReference.InWindow(lineSession, current, sessions));
        }
    }
}
