using Odysseus.Services.Report;

namespace Odysseus.Tests;

public class RunReportWatchTests
{
    private static RunSnapshot Idle() => new(
        false, false, "", false,
        RunPhase.Idle, "", RunPhase.Idle, "", RunPhase.Idle, "", false);

    [Fact]
    public void AStoryRun_IsOnePost_WhenItEnds()
    {
        var watch = new RunReportWatch();
        Assert.Empty(watch.Observe(Idle()));
        for (var i = 0; i < 50; i++)
            Assert.Empty(watch.Observe(Idle() with { QuestDriving = true, QuestStatus = $"quest {i}" }));

        var post = Assert.Single(watch.Observe(Idle() with { QuestStatus = "Reached level 50 — stopping as configured (12 quests, 3:20)." }));
        Assert.Equal("quest run ended: Reached level 50 — stopping as configured (12 quests, 3:20).", post);
        Assert.Empty(watch.Observe(Idle()));
    }

    [Fact]
    public void AStopByHand_SaysNothing()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { QuestDriving = true, QuestStatus = "Walking" });

        Assert.Empty(watch.Observe(Idle())); // Stop() clears the status line
    }

    [Fact]
    public void AFault_IsReported_AndClearingItLaterIsNotASecondPost()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { QuestDriving = true });

        Assert.Equal("quest run faulted: Step 4 failed: no path", Assert.Single(watch.Observe(Idle() with { QuestFaulted = true, QuestStatus = "Step 4 failed: no path" })));
        Assert.Empty(watch.Observe(Idle()));
    }

    [Fact]
    public void ASocietysDailies_AreOnePost_NotOnePerDaily()
    {
        var watch = new RunReportWatch();
        for (var daily = 0; daily < 3; daily++)
        {
            Assert.Empty(watch.Observe(Idle() with { Society = RunPhase.Active, QuestDriving = true, QuestStatus = "running a daily" }));
            Assert.Empty(watch.Observe(Idle() with { Society = RunPhase.Active, QuestStatus = "Quest complete — 1 done in 0:04." }));
        }

        Assert.Equal("allied society dailies finished — Ixal: done.",
            Assert.Single(watch.Observe(Idle() with { Society = RunPhase.Done, SocietyStatus = "Ixal: done." })));
    }

    [Fact]
    public void ADailyStillDriving_WhenTheSocietyEnds_IsNotAQuestRun()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { Society = RunPhase.Active, QuestDriving = true });

        var posts = watch.Observe(Idle() with { Society = RunPhase.Done, SocietyStatus = "Ixal: done.", QuestDriving = true });
        Assert.Single(posts);
        Assert.Empty(watch.Observe(Idle() with { QuestStatus = "Quest complete — 1 done in 0:04." }));
    }

    [Fact]
    public void AQuestAnotherPluginAskedFor_IsLeftToThatPlugin()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { QuestDriving = true, QuestForOther = true });

        Assert.Empty(watch.Observe(Idle() with { QuestStatus = "Stopped after the quest, as armed — 1 done in 0:12." }));
    }

    [Fact]
    public void AStopAnotherPluginAskedFor_IsLeftToThatPlugin()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { Delivery = RunPhase.Active });

        Assert.Empty(watch.Observe(Idle() with { Delivery = RunPhase.Idle, StopAskedByPlugin = true }));
    }

    [Theory]
    [InlineData(RunPhase.Done, "custom deliveries finished — Zhloe: 6 delivered")]
    [InlineData(RunPhase.Blocked, "custom deliveries stopped: Zhloe: 6 delivered")]
    [InlineData(RunPhase.Faulted, "custom deliveries faulted: Zhloe: 6 delivered")]
    public void ADeliveryRun_SaysHowItEnded(RunPhase end, string expected)
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { Delivery = RunPhase.Active });

        Assert.Equal(expected, Assert.Single(watch.Observe(Idle() with { Delivery = end, DeliveryStatus = "Zhloe: 6 delivered" })));
    }

    [Fact]
    public void AWorkList_IsOnePost_NotOnePerJob()
    {
        var watch = new RunReportWatch();
        watch.Observe(Idle() with { Work = RunPhase.Active });
        watch.Observe(Idle() with { Work = RunPhase.Active, Society = RunPhase.Active });
        Assert.Empty(watch.Observe(Idle() with { Work = RunPhase.Active, Society = RunPhase.Done, SocietyStatus = "Ixal: done." }));
        watch.Observe(Idle() with { Work = RunPhase.Active, Delivery = RunPhase.Active });
        Assert.Empty(watch.Observe(Idle() with { Work = RunPhase.Active, Delivery = RunPhase.Done }));

        Assert.Equal("work list finished — Done: 2 job(s).",
            Assert.Single(watch.Observe(Idle() with { Work = RunPhase.Done, WorkStatus = "Done: 2 job(s)." })));
    }
}
