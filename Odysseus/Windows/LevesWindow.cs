using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Odysseus.Config;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Leves;
using Odysseus.Services.Quest;

namespace Odysseus.Windows;

/// <summary>
/// Crafting leves: the allowances in hand, which leve each crafter would be levelled on next and
/// why, and the levemetes with the quest that opens each.
///
/// <para>
/// The picks shown are the levelling run's own (<see cref="LevePicker"/>), so what is read here
/// is what Start will take.
/// </para>
/// </summary>
public sealed class LevesWindow : OdysseusWindow
{
    /// <summary>The picks and unlock plans are worked out this often, not every frame.</summary>
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(1);

    private readonly OdysseusConfig _config;
    private readonly Action _save;
    private readonly LeveCatalog _catalog;
    private readonly ILeveState _state;
    private readonly IRecipeLookup _recipes;
    private readonly UnlockPlanner _unlock;
    private readonly LeveRunner _runner;
    private readonly Func<ulong> _character;

    private readonly Dictionary<uint, LevePickResult> _picks = new();
    private readonly Dictionary<uint, GatherLevePickResult> _gatherPicks = new();
    /// <summary>By class: the better leve passed over, for a class that does not meet its requirements or a material that cannot be had, and why.</summary>
    private readonly Dictionary<uint, string> _unmet = new();
    private readonly Dictionary<ushort, ChainPlan> _plans = new();
    private DateTime _refreshed;
    private string _status = string.Empty;

    private static float ActionWidth => ImGui.CalcTextSize("Unlock").X + ImGui.GetFrameHeight() + ImGui.GetStyle().FramePadding.X * 4f;

    public LevesWindow(OdysseusConfig config, Action save, LeveCatalog catalog, ILeveState state, IRecipeLookup recipes,
        UnlockPlanner unlock, LeveRunner runner, Func<ulong> character)
        : base("Odysseus Leves##OdysseusLeves")
    {
        _config = config;
        _save = save;
        _catalog = catalog;
        _state = state;
        _recipes = recipes;
        _unlock = unlock;
        _runner = runner;
        _character = character;
        Size = new Vector2(760, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(520, 300), MaximumSize = new Vector2(1200, 1400) };
    }

    public override void Draw()
    {
        if (!_catalog.Loaded)
        {
            ImGui.TextColored(OdysseusTheme.TextSecondary, "Reading the leve sheets…");
            return;
        }
        if (_catalog.Failure.Length > 0)
        {
            OdysseusTheme.TextWrappedColored(OdysseusTheme.StatusRed, _catalog.Failure);
            return;
        }

        var character = _character();
        if (character == 0)
        {
            ImGui.TextColored(OdysseusTheme.TextSecondary, "Log in to see this character's leves.");
            return;
        }
        if (!_config.LeveLeveling.TryGetValue(character, out var settings))
            settings = new LeveLevelingSettings();

        var allowances = _state.Allowances;
        ImGui.TextColored(OdysseusTheme.TextSecondary, $"Leve allowances: {allowances} / 100");
        if (_state.NextAllowancesUtc is { } next && next > DateTime.UtcNow)
        {
            var wait = next - DateTime.UtcNow;
            ImGui.SameLine(0f, 16f);
            ImGui.TextColored(OdysseusTheme.TextDisabled, $"next in {(int)wait.TotalHours}h {wait.Minutes:00}m");
        }
        ImGui.Separator();

        if (DateTime.UtcNow - _refreshed > Refresh)
            Recalculate(settings, allowances);

        DrawSettings(character, settings);
        DrawRun(settings);
        DrawJobs(character, settings);
        ImGui.Spacing();
        DrawLevemetes();

        ImGui.Spacing();
        if (_status.Length > 0)
            OdysseusTheme.TextWrappedColored(OdysseusTheme.TextSecondary, _status);
        OdysseusTheme.TextWrappedColored(OdysseusTheme.TextDisabled,
            "Start levels the ticked classes in order: it has the items made, takes the leve, and hands them in. " +
            "Unlock adds the levemete's quest chain to the priority list. Every A Realm Reborn unlock quest has the " +
            "character complete a battle leve: Odysseus runs the ones won by killing what the leve marks, the escorts, hunts and searches, on a combat class. " +
            "The others (an item to use, a disguise to see through) hold the run — do the leve, then press Skip.");
    }

    private void DrawRun(LeveLevelingSettings settings)
    {
        if (!_runner.IsFinished)
        {
            if (OdysseusTheme.StopButton("Stop##leves", new Vector2(70, 22)))
                _runner.Stop();
            ImGui.SameLine();
            var after = _runner.StopAfterLeve;
            if (OdysseusTheme.IconTextButton(FontAwesomeIcon.FlagCheckered, after ? "Stopping after this leve" : "Stop after this leve",
                    after ? OdysseusTheme.GreenDark : OdysseusTheme.NeutralDark,
                    after ? "Click to carry on after this leve after all."
                          : "Finish the leve in hand — hand it in, or gather it and take the lift back — then stop.\nOnly this leve's items are crafted."))
                _runner.ToggleStopAfterLeve();
            OdysseusTheme.TextWrappedColored(OdysseusTheme.WakeFoam, $"● {_runner.StatusLine}");
            return;
        }

        var why = !_config.Enabled ? "Enable Odysseus first."
            : settings.Jobs.Count == 0 ? "Tick a class below first."
            : string.Empty;
        using (ImRaii.Disabled(why.Length > 0))
        {
            if (OdysseusTheme.IconTextButton(FontAwesomeIcon.Play, "Start", OdysseusTheme.GreenDark,
                    why.Length > 0 ? why : "Do leves with the ticked classes until they reach the target level or the allowances run out."))
                Begin(settings, one: false);
            ImGui.SameLine();
            if (OdysseusTheme.IconTextButton(FontAwesomeIcon.Vial, "Test run — one leve", OdysseusTheme.NeutralDark,
                    why.Length > 0 ? why : "Run a single leve end to end, then stop."))
                Begin(settings, one: true);
        }
        if (_runner.StatusLine.Length > 0)
            OdysseusTheme.TextWrappedColored(_runner.State switch
            {
                LeveRunState.Faulted => OdysseusTheme.StatusRed,
                LeveRunState.Blocked => OdysseusTheme.StatusYellow,
                _ => OdysseusTheme.TextSecondary,
            }, _runner.StatusLine);
    }

    private void Begin(LeveLevelingSettings settings, bool one)
        => _runner.Start(new LevelingGoal(settings.Jobs.ToList(), settings.TargetLevel, settings.AllowanceReserve, settings.HighQuality, one, settings.KeepGoing,
            settings.BuyGear, settings.GilToKeep, settings.SellOldTools, settings.Spend));

    private void Recalculate(LeveLevelingSettings settings, int allowances)
    {
        _refreshed = DateTime.UtcNow;
        _picks.Clear();
        _gatherPicks.Clear();
        _unmet.Clear();
        _plans.Clear();
        var spendable = Math.Max(0, allowances - settings.AllowanceReserve);
        foreach (var job in _catalog.Jobs)
        {
            var level = _state.JobLevel(job.ClassJobId);
            if (level <= 0) continue;
            var passedOver = new HashSet<ushort>();
            while (true)
            {
                var result = _picks[job.ClassJobId] = LevePicker.Pick(
                    new LevePickRequest(job.ClassJobId, job.CraftType, level, _state.ExpToNextLevel(job.ClassJobId), spendable, settings.HighQuality,
                        ForGil: level >= settings.TargetLevel),
                    _catalog.Leves.Where(l => !passedOver.Contains(l.LeveId)), _state.IsUnlocked, _recipes);
                if (result.Pick is not { } pick || _runner.Unmet(pick.Leve, settings.Spend) is not { } unmet) break;
                passedOver.Add(pick.Leve.LeveId);
                _unmet.TryAdd(job.ClassJobId, $"{pick.Leve.Name} (Lv {pick.Leve.Level}): {unmet}.");
            }
        }
        foreach (var job in _catalog.GatherJobs)
        {
            var level = _state.JobLevel(job.ClassJobId);
            if (level <= 0) continue;
            if (job.ClassJobId == LeveCatalog.Fisher)
                _picks[job.ClassJobId] = LevePicker.PickFish(level, spendable, level >= settings.TargetLevel, _catalog.Leves, _state.IsUnlocked, _runner.WhyNotFish);
            else
                _gatherPicks[job.ClassJobId] = LevePicker.PickGather(job.ClassJobId, level, _catalog.GatherLeves, _state.IsUnlocked);
        }
        foreach (var levemete in _catalog.Levemetes)
            if (levemete.UnlockQuestId != 0 && !_state.IsUnlocked(levemete) && !_plans.ContainsKey(levemete.UnlockQuestId))
                _plans[levemete.UnlockQuestId] = _unlock.Plan(levemete.UnlockQuestId);
    }

    private void Store(ulong character, LeveLevelingSettings settings)
    {
        _config.LeveLeveling[character] = settings;
        _save();
        _refreshed = default; // the picks follow the settings at once
    }

    private void DrawSettings(ulong character, LeveLevelingSettings settings)
    {
        var target = settings.TargetLevel;
        ImGui.SetNextItemWidth(90f);
        if (ImGui.InputInt("Target level##leves", ref target))
        {
            settings.TargetLevel = Math.Clamp(target, 1, 100);
            Store(character, settings);
        }
        ImGui.SameLine(0f, 16f);
        var reserve = settings.AllowanceReserve;
        ImGui.SetNextItemWidth(90f);
        if (ImGui.InputInt("Allowances to keep##leves", ref reserve))
        {
            settings.AllowanceReserve = Math.Clamp(reserve, 0, 100);
            Store(character, settings);
        }
        ImGui.SameLine(0f, 16f);
        var hq = settings.HighQuality;
        if (ImGui.Checkbox("Hand in high quality##leves", ref hq))
        {
            settings.HighQuality = hq;
            Store(character, settings);
        }
        var keepGoing = settings.KeepGoing;
        if (ImGui.Checkbox("Keep going at the target level##leves", ref keepGoing))
        {
            settings.KeepGoing = keepGoing;
            Store(character, settings);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Classes still under the target are levelled first. Then the ticked classes at it go on doing\n" +
                             "leves, the best paid in gil for each allowance, until the allowances run out.");
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(OdysseusTheme.TextSecondary, "Buy materials with");
        DrawSpend(character, settings, LeveCurrency.Seals, "Company seals",
            "From your Grand Company's quartermaster: Pudding Flesh, Minium, Aqueous Whetstone.");
        DrawSpend(character, settings, LeveCurrency.Scrips, "Scrips",
            "From the scrip exchange: Bouillon Cube, Solstice Garlic and most aethersands.");
        DrawSpend(character, settings, LeveCurrency.Gemstones, "Bicolor gemstones",
            "From the gemstone trader of a zone, Shadowbringers and later: skins, vines and other monster drops.\n" +
            "Only for a drop Orion cannot hunt now. One it can hunt is hunted.");
        var buyGear = settings.BuyGear;
        if (ImGui.Checkbox("Buy better gear##leves", ref buyGear))
        {
            settings.BuyGear = buyGear;
            Store(character, settings);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("For the crafter or gatherer whose leve is next. Before the leve is taken or crafted for, better gear is\n" +
                             "bought from gil vendors: tools as soon as a better one can be used, other pieces once they are 5 levels\n" +
                             "behind. Charon puts it on and saves the gearset, so Charon is needed. Takes effect at the next Start.");
        if (!buyGear) return;
        ImGui.SameLine(0f, 16f);
        var keep = settings.GilToKeep;
        ImGui.SetNextItemWidth(120f);
        if (ImGui.InputInt("Gil to keep##leves", ref keep, 1000, 10000))
        {
            settings.GilToKeep = Math.Max(0, keep);
            Store(character, settings);
        }
        var sellOld = settings.SellOldTools;
        if (ImGui.Checkbox("Sell the replaced tools##leves", ref sellOld))
        {
            settings.SellOldTools = sellOld;
            Store(character, settings);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Main-hand and off-hand tools of that class in the Armoury Chest that are worse than the ones worn\n" +
                             "are taken out and sold to a vendor. Only tools a gil vendor sells. Never one in a saved gearset, a\n" +
                             "high-quality one or one with materia. Takes effect at the next Start.");
    }

    private void DrawSpend(ulong character, LeveLevelingSettings settings, LeveCurrency currency, string label, string from)
    {
        ImGui.SameLine(0f, 16f);
        var on = settings.Spend.HasFlag(currency);
        if (ImGui.Checkbox($"{label}##levespend", ref on))
        {
            settings.Spend = on ? settings.Spend | currency : settings.Spend & ~currency;
            Store(character, settings);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(from + "\nOnly what a leve needs and cannot be had another way. Unticked, a leve that needs one is skipped,\n" +
                             "and chat and the class's line below say why. Takes effect at the next Start.");
    }

    private void DrawJobs(ulong character, LeveLevelingSettings settings)
    {
        if (!ImGui.BeginTable("##levejobs", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit))
            return;
        ImGui.TableSetupColumn("##on", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight());
        ImGui.TableSetupColumn("Class", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Leatherworker").X + 8f);
        ImGui.TableSetupColumn("Level", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Level").X + 8f);
        ImGui.TableSetupColumn("Next leve", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableHeadersRow();

        foreach (var job in _catalog.Jobs.Concat(_catalog.GatherJobs))
        {
            using var rowId = Dalamud.Interface.Utility.Raii.ImRaii.PushId((int)job.ClassJobId);
            var level = _state.JobLevel(job.ClassJobId);
            var have = level > 0;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(!have))
            {
                var on = settings.Jobs.Contains(job.ClassJobId);
                if (ImGui.Checkbox("##on", ref on))
                {
                    if (on) settings.Jobs.Add(job.ClassJobId);
                    else settings.Jobs.Remove(job.ClassJobId);
                    Store(character, settings);
                }
            }

            ImGui.TableNextColumn();
            ImGui.TextColored(have ? OdysseusTheme.TextPrimary : OdysseusTheme.TextDisabled, job.Name);

            ImGui.TableNextColumn();
            ImGui.TextColored(have ? OdysseusTheme.TextSecondary : OdysseusTheme.TextDisabled, have ? level.ToString() : "—");

            ImGui.TableNextColumn();
            if (!have)
                ImGui.TextColored(OdysseusTheme.TextDisabled, "class not taken up");
            else if (level >= settings.TargetLevel && !settings.KeepGoing)
                ImGui.TextColored(OdysseusTheme.StatusGreen, "at the target level");
            else if (_picks.TryGetValue(job.ClassJobId, out var result))
            {
                var unmet = _unmet.GetValueOrDefault(job.ClassJobId);
                if (result.Pick is not null || unmet is null)
                    DrawPick(result, forGil: level >= settings.TargetLevel);
                if (unmet is not null)
                    OdysseusTheme.TextWrappedColored(OdysseusTheme.StatusRed, unmet);
            }
            else if (_gatherPicks.TryGetValue(job.ClassJobId, out var gathering))
                DrawGatherPick(gathering);
        }
        ImGui.EndTable();
    }

    private static void DrawGatherPick(GatherLevePickResult result)
    {
        if (result.Leve is not { } leve)
        {
            OdysseusTheme.TextWrappedColored(OdysseusTheme.StatusYellow, result.Reason);
            return;
        }
        ImGui.TextColored(OdysseusTheme.TextPrimary, $"{leve.Name} (Lv {leve.Level})");
        ImGui.SameLine();
        ImGui.TextColored(OdysseusTheme.TextDisabled, "gathered by Demeter");
        OdysseusTheme.TextWrappedColored(OdysseusTheme.TextSecondary,
            $"{leve.Levemete!.Name} · " + (leve.Gather.Count > 0
                ? $"gather {leve.Gather.Count}× {leve.Gather.ItemName}"
                : $"gather {leve.Gather.ItemName} at every location it marks") +
            (leve.AllowanceCost > 1 ? $" · {leve.AllowanceCost} allowances a run" : string.Empty));
    }

    private static void DrawPick(LevePickResult result, bool forGil)
    {
        if (result.Pick is not { } pick)
        {
            OdysseusTheme.TextWrappedColored(OdysseusTheme.StatusYellow, result.Reason);
            return;
        }

        var leve = pick.Leve;
        var items = string.Join(" + ", leve.Items.Select(i => $"{i.Count * leve.HandIns * pick.Runs}× {i.Name}"));
        ImGui.TextColored(OdysseusTheme.TextPrimary, $"{leve.Name} (Lv {leve.Level}) ×{pick.Runs}");
        ImGui.SameLine();
        ImGui.TextColored(OdysseusTheme.TextDisabled, forGil ? $"{pick.GilPerAllowance:N0} gil / allowance" : $"{pick.ExpPerAllowance:N0} exp / allowance");
        OdysseusTheme.TextWrappedColored(OdysseusTheme.TextSecondary,
            $"{leve.Levemete!.Name} → {leve.Client.Name} · {(leve.Fished ? "catch" : "make")} {items}" +
            (leve.HandIns > 1 ? $" · {leve.HandIns} hand-ins a run" : string.Empty) +
            (leve.AllowanceCost > 1 ? $" · {leve.AllowanceCost} allowances a run" : string.Empty));
        if (result.LockedBetter is { } better)
            OdysseusTheme.TextWrappedColored(OdysseusTheme.StatusYellow,
                $"Better once {better.Levemete!.Name} is unlocked: {better.Name} (Lv {better.Level}).");
    }

    private void DrawLevemetes()
    {
        var levels = _catalog.Leves
            .Where(l => l.Levemete is not null)
            .GroupBy(l => l.Levemete!.NpcDataId)
            .ToDictionary(g => g.Key, g => (Min: g.Min(l => l.Level), Max: g.Max(l => l.Level)));

        var lockedArr = _catalog.Levemetes
            .Where(l => l.IsArr && l.UnlockQuestId != 0 && !_state.IsUnlocked(l))
            .ToList();
        ImGui.TextColored(OdysseusTheme.TextSecondary, "Levemetes");
        if (lockedArr.Count > 0)
        {
            ImGui.SameLine(0f, 16f);
            if (OdysseusTheme.IconTextButton(FontAwesomeIcon.Unlock, "Unlock all A Realm Reborn", OdysseusTheme.AccentDim,
                    "Queue the unlock quest of every locked A Realm Reborn levemete, lowest level first."))
                UnlockAll(lockedArr);
        }

        if (!ImGui.BeginTable("##levemetes", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit))
            return;
        ImGui.TableSetupColumn("Levemete", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Crafting leves", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Crafting leves").X + 8f);
        ImGui.TableSetupColumn("##act", ImGuiTableColumnFlags.WidthFixed, ActionWidth);
        ImGui.TableHeadersRow();

        foreach (var levemete in _catalog.Levemetes)
        {
            using var rowId = Dalamud.Interface.Utility.Raii.ImRaii.PushId((int)levemete.NpcDataId);
            var open = _state.IsUnlocked(levemete);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(open ? OdysseusTheme.TextPrimary : OdysseusTheme.TextDisabled, levemete.Name);

            ImGui.TableNextColumn();
            ImGui.TextColored(OdysseusTheme.TextSecondary, levemete.Zone);

            ImGui.TableNextColumn();
            ImGui.TextColored(OdysseusTheme.TextSecondary, !levels.TryGetValue(levemete.NpcDataId, out var range) ? "—"
                : range.Min == range.Max ? $"Lv {range.Min}" : $"Lv {range.Min}–{range.Max}");

            ImGui.TableNextColumn();
            if (open)
            {
                ImGui.TextColored(OdysseusTheme.StatusGreen, "open");
                continue;
            }

            _plans.TryGetValue(levemete.UnlockQuestId, out var plan);
            if (plan is { Unobtainable.Count: > 0 })
            {
                // Not a missing path: the game never offers this chain to this character.
                ImGui.TextColored(OdysseusTheme.TextDisabled, "not for you");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(
                        "This character can never take the quest that opens this levemete. Leves of Bentbranch,\n" +
                        "Swiftperch and Horizon each go only to characters who started in that city (Gridania,\n" +
                        "Limsa Lominsa, Ul'dah) — and the town levemete there opens with the same quest.");
                continue;
            }
            using (ImRaii.Disabled(plan is null || !plan.IsRunnable))
            {
                var tip = plan is null ? "Working out the quest chain…"
                    : $"Queue the unlock chain — {plan.Summary}." +
                      (levemete.TrialLeveName.Length > 0 ? $" Start runs it from the main window. The battle leve \"{levemete.TrialLeveName}\" is run if it is a kill, escort, hunt or search leve; otherwise the run holds there — do it, then press Skip." : " Start runs it from the main window.");
                if (OdysseusTheme.IconTextButton(FontAwesomeIcon.Unlock, "Unlock", OdysseusTheme.AccentDim, tip, new Vector2(ActionWidth, 22)))
                {
                    var queued = _unlock.Queue(levemete.UnlockQuestId, levemete.Name);
                    _status = $"{levemete.Name}: queued {queued.Steps.Count} quest(s) — {string.Join(" → ", queued.Steps.Select(s => s.Name))}";
                }
            }
        }
        ImGui.EndTable();
    }

    private void UnlockAll(IReadOnlyList<Levemete> locked)
    {
        // Lowest quest first: the level-10 quests are what every later one waits on.
        var quests = locked
            .Select(l => (Levemete: l, Plan: _unlock.Plan(l.UnlockQuestId)))
            .Where(x => x.Plan.IsRunnable)
            .GroupBy(x => x.Levemete.UnlockQuestId)
            .Select(g => g.First())
            .OrderBy(x => x.Plan.Steps[^1].Level)
            .ToList();
        var queued = 0;
        foreach (var (levemete, _) in quests)
            queued += _unlock.Queue(levemete.UnlockQuestId, levemete.Name).Steps.Count;
        var skipped = locked.Select(l => l.UnlockQuestId).Distinct().Count() - quests.Count;
        _status = $"Queued {queued} quest(s) for {quests.Count} levemete unlock(s)" +
                  (skipped > 0 ? $"; {skipped} cannot be run on this character yet." : ".");
    }
}
