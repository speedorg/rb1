using NUnit.Framework;

namespace Vice.Tests
{
    public class SprintTuningTests
    {
        /// The sprint beat (#1) measures the CharLab player only; the Main player's tuning is checked here too.
        [Test]
        public void SprintIsAtLeast1_3xWalk()
        {
            Assert.GreaterOrEqual(MoveSpeeds.Sprint, MoveSpeeds.SprintGain * MoveSpeeds.Walk, "Main player (RagdollFactory)");
            Assert.GreaterOrEqual(MoveSpeeds.LabSprint, MoveSpeeds.SprintGain * MoveSpeeds.LabWalk, "CharLab player (GameSetup, the sprint beat)");
        }
    }
}
