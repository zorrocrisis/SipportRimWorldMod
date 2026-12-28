using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace StoryRecognition.Dialogue
{
    public class DialogueRecord : IExposable
    {
        public string EventId;        // ties back to your SL_Timestamp_..._ID tag
        public string EventSummary;   // short text, same shape as your existing log lines
        public string SourcePawnId;   // who told them; null if witnessed directly
        public int TickLearned;
        public string ReportedVersion; // reported speech version
        public string Reply;
        public string TargetPawnId;   // who the speech was directed to
        public bool IsReportedSpeech; // true if this was reported speech, false if it was witnessed directly
        public string OwnerPawnId;    // whose unique line this is (only used when saving)
        public List<string> Sources;  // full log lines the line was written from (null if unknown)

        /// <summary>A copy to fill names into, leaving this record's "[N]" placeholders intact.</summary>
        public DialogueRecord Copy() => (DialogueRecord)MemberwiseClone();

        public void ExposeData()
        {
            Scribe_Values.Look(ref EventId, "eventId");
            Scribe_Values.Look(ref EventSummary, "eventSummary");
            Scribe_Values.Look(ref SourcePawnId, "sourcePawnId");
            Scribe_Values.Look(ref TickLearned, "tickLearned");
            Scribe_Values.Look(ref ReportedVersion, "reportedVersion");
            Scribe_Values.Look(ref Reply, "reply");
            Scribe_Values.Look(ref TargetPawnId, "targetPawnId");
            Scribe_Values.Look(ref IsReportedSpeech, "isReportedSpeech");
            Scribe_Values.Look(ref OwnerPawnId, "ownerPawnId");
            Scribe_Collections.Look(ref Sources, "sources", LookMode.Value);   // absent in older saves: stays null
        }
    }

    /// <summary>
    /// A dialogue line as it was spoken and logged, kept with the game so the reference
    /// channel can read lines from earlier sessions (each session has its own log folder).
    /// </summary>
    public class SpokenLine : IExposable
    {
        public int Session;           // the session it was spoken in (DialogueManager's counter)
        public string LogLine;        // the full dialogue log line, as in dialogue_logs.txt
        public List<string> Sources;  // full log lines it was written from (null if unknown)

        public void ExposeData()
        {
            Scribe_Values.Look(ref Session, "session");
            Scribe_Values.Look(ref LogLine, "logLine");
            Scribe_Collections.Look(ref Sources, "sources", LookMode.Value);
        }
    }

    public static class DialogueHelper
    {

        // Percentage of the screen which forms a rectangle.
        // If the pair's midpoint is within this rectangle, they are considered to be in focus.
        const float focusMin = 0.25f;
        const float focusMax = 0.75f;

        public static bool AreColonistsBeingLookedAt(Pawn a, Pawn b)
        {
            Camera camera = Find.Camera;

            if (camera == null)
                return false;

            Vector3 aScreen = camera.WorldToScreenPoint(a.DrawPos);
            Vector3 bScreen = camera.WorldToScreenPoint(b.DrawPos);

            if (!IsScreenPointVisible(aScreen) ||
                !IsScreenPointVisible(bScreen))
                return false;

            // The pair's midpoint in screen space.
            Vector2 pairCenter = new Vector2(
                (aScreen.x + bScreen.x) * 0.5f,
                (aScreen.y + bScreen.y) * 0.5f
            );

            // Central 50% of the screen.
            float minX = Screen.width * focusMin;
            float maxX = Screen.width * focusMax;
            float minY = Screen.height * focusMin;
            float maxY = Screen.height * focusMax;

            return pairCenter.x >= minX &&
                   pairCenter.x <= maxX &&
                   pairCenter.y >= minY &&
                   pairCenter.y <= maxY;
        }

        private static bool IsScreenPointVisible(Vector3 screenPos)
        {
            return screenPos.z > 0f &&
                   screenPos.x >= 0f &&
                   screenPos.x <= Screen.width &&
                   screenPos.y >= 0f &&
                   screenPos.y <= Screen.height;
        }


    }
}
