using System.Collections.Generic;

namespace Odysseus.Services.Report;

/// <summary>Where a society, delivery or work run stands this frame, as far as reporting cares.</summary>
public enum RunPhase
{
    /// <summary>Nothing running, or stopped by hand (the player is at the keyboard and needs no post).</summary>
    Idle,
    Active,
    Done,
    /// <summary>A deliberate stop with a reason (deliveries: scrip cap, no materials).</summary>
    Blocked,
    Faulted,
}

/// <summary>One frame of Odysseus's runs.</summary>
/// <param name="QuestDriving">The quest controller is driving (any state but Idle / Faulted).</param>
/// <param name="QuestForOther">A quest drive right now belongs to something else: a society's daily,
/// the work list, or one quest another plugin asked for over IPC (that plugin reports its own runs).</param>
/// <param name="StopAskedByPlugin">Another plugin asked for a stop after the run (Argus, before it moves
/// the character): an end it caused is that plugin's business, not a post.</param>
public sealed record RunSnapshot(
    bool QuestDriving, bool QuestFaulted, string QuestStatus, bool QuestForOther,
    RunPhase Society, string SocietyStatus,
    RunPhase Delivery, string DeliveryStatus,
    RunPhase Work, string WorkStatus,
    bool StopAskedByPlugin);

/// <summary>
/// Turns Odysseus's runs into one report per WHOLE run, for Charon to pass to Styx and Discord. There is
/// no single place every run ends, and the quest controller stops once per daily inside a society run,
/// so this watches each run go from busy to finished instead, frame by frame:
/// a story run of fifty quests is one post, a society's three dailies are one post, a delivery run is one.
/// Stops by hand say nothing (the player is there); faults always say why.
/// </summary>
public sealed class RunReportWatch
{
    private bool _questWas;
    private bool _questReportable;
    private RunPhase _societyWas = RunPhase.Idle;
    private bool _societyInWork;
    private RunPhase _deliveryWas = RunPhase.Idle;
    private bool _deliveryInWork;
    private RunPhase _workWas = RunPhase.Idle;

    /// <summary>The sentences to report this frame (usually none).</summary>
    public IReadOnlyList<string> Observe(RunSnapshot s)
    {
        var reports = new List<string>();
        var workActive = s.Work == RunPhase.Active;

        // Quest: ownership is decided when the drive starts, not when it ends - a society's last daily
        // can still be driving in the frame the society itself finishes.
        if (s.QuestDriving && !_questWas)
            _questReportable = !s.QuestForOther && s.Society != RunPhase.Active && !workActive;
        if (!s.QuestDriving && _questWas && _questReportable && !s.StopAskedByPlugin)
        {
            var status = Clean(s.QuestStatus);
            if (s.QuestFaulted)
                reports.Add(status.Length > 0 ? $"quest run faulted: {status}" : "quest run faulted");
            else if (status.Length > 0)
                reports.Add($"quest run ended: {status}");
        }

        _questWas = s.QuestDriving;

        if (s.Society == RunPhase.Active && _societyWas != RunPhase.Active)
            _societyInWork = workActive;
        if (_societyWas == RunPhase.Active && s.Society != RunPhase.Active && !_societyInWork && !s.StopAskedByPlugin)
            Add(reports, s.Society, "allied society dailies", s.SocietyStatus);
        _societyWas = s.Society;

        if (s.Delivery == RunPhase.Active && _deliveryWas != RunPhase.Active)
            _deliveryInWork = workActive;
        if (_deliveryWas == RunPhase.Active && s.Delivery != RunPhase.Active && !_deliveryInWork && !s.StopAskedByPlugin)
            Add(reports, s.Delivery, "custom deliveries", s.DeliveryStatus);
        _deliveryWas = s.Delivery;

        if (_workWas == RunPhase.Active && s.Work != RunPhase.Active && !s.StopAskedByPlugin)
            Add(reports, s.Work, "work list", s.WorkStatus);
        _workWas = s.Work;

        return reports;
    }

    private static void Add(List<string> reports, RunPhase end, string what, string status)
    {
        var text = Clean(status);
        switch (end)
        {
            case RunPhase.Done:
                reports.Add(text.Length > 0 ? $"{what} finished — {text}" : $"{what} finished");
                break;
            case RunPhase.Blocked:
                reports.Add(text.Length > 0 ? $"{what} stopped: {text}" : $"{what} stopped");
                break;
            case RunPhase.Faulted:
                reports.Add(text.Length > 0 ? $"{what} faulted: {text}" : $"{what} faulted");
                break;
        }
    }

    private static string Clean(string? text) => (text ?? string.Empty).Trim();
}
