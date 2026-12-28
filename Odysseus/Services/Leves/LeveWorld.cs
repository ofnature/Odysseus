using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Odysseus.Services.Run;

namespace Odysseus.Services.Leves;

/// <summary>
/// The levemete's leve list (the <c>GuildLeve</c> window with <c>JournalDetail</c> beside it).
/// Everything else a leve run touches — talking, menus, the hand-over window — is the step
/// world's.
/// </summary>
public interface ILeveWorld
{
    /// <summary>The leve list is up, with its detail pane.</summary>
    bool IsLeveListOpen { get; }

    /// <summary>The leves the levemete has loaded into the list. Empty while it is still loading.</summary>
    IReadOnlyList<ushort> OfferedLeves { get; }

    /// <summary>The leve the detail pane is showing, 0 for none.</summary>
    ushort SelectedLeve { get; }

    /// <summary>
    /// Put the list on a crafter's tab. True when it already is; false when a click was sent (ask
    /// again next pass) or the tab is not there.
    /// </summary>
    bool ShowJobTab(uint classJobId, int leveLevel);

    /// <summary>Select a leve in the list, which fills the detail pane.</summary>
    void SelectLeve(ushort leveId);

    /// <summary>Press Accept on the detail pane for the leve it is showing.</summary>
    void AcceptLeve(ushort leveId);

    void CloseLeveList();

    /// <summary>What the levemete's menu calls its crafting leves, in the client's language.</summary>
    IReadOnlyList<string> TradecraftMenuTexts { get; }

    /// <summary>What the levemete's menu calls its gathering leves, in the client's language.</summary>
    IReadOnlyList<string> FieldcraftMenuTexts { get; }

    /// <summary>What the levemete's menu calls collecting a finished leve's reward, in the client's language.</summary>
    IReadOnlyList<string> RewardMenuTexts { get; }
}

/// <summary>
/// The real window.
///
/// <para>
/// What each click sends was read out of Chilled Leves 1.0.2.7 (Ice), which drives the same two
/// windows, and has not yet been recorded here with <c>/od record GuildLeve</c>:
/// </para>
/// <list type="bullet">
/// <item>Select a leve: <c>GuildLeve</c> callback <c>13, 0, leveId</c> (the id unsigned), sent only
/// once the list has loaded.</item>
/// <item>Accept: <c>JournalDetail</c> callback <c>3, leveId</c>.</item>
/// <item>Close: <c>GuildLeve</c> callback <c>-1</c>.</item>
/// <item>Tabs are radio buttons: Tradecraft is node 11 where the levemete also gives battle leves
/// (leves under level 60) and node 13 where it does not; a crafter's own tab is node
/// <c>ClassJob + 7</c> (Carpenter 15 … Culinarian 22).</item>
/// <item>Fieldcraft is node 10 there and node 12 otherwise; a gatherer's own tab is node
/// <c>ClassJob - 1</c> (Miner 15, Botanist 16, Fisher 17) — the crafters' buttons, relabelled.</item>
/// <item>The menu entry is row 3 or row 16 of the <c>leve/GuildleveAssignment</c> text sheet;
/// gathering leves' is row 2 or row 15.</item>
/// </list>
/// </summary>
public sealed unsafe class LeveWorld : ILeveWorld
{
    private const string ListWindow = "GuildLeve";
    private const string DetailWindow = "JournalDetail";

    /// <summary>EventHandlerContent of a levemete's assignment handler.</summary>
    private const int AssignmentContent = 6;

    private readonly IGameGui _gameGui;
    private readonly IDataManager _data;
    private readonly Action<string> _log;
    private IReadOnlyList<string>? _menuTexts;
    private IReadOnlyList<string>? _fieldMenuTexts;

    public LeveWorld(IGameGui gameGui, IDataManager data, Action<string> log)
    {
        _gameGui = gameGui;
        _data = data;
        _log = log;
    }

    public bool IsLeveListOpen => Window(ListWindow) != null && Window(DetailWindow) != null;

    public IReadOnlyList<ushort> OfferedLeves
    {
        get
        {
            var offered = new List<ushort>();
            try
            {
                var handler = Handler();
                if (handler == null || handler->SheetWaiter != null) return offered;
                foreach (ref var category in handler->AssignmentLists.AsSpan())
                    foreach (ref var group in category.Groups.AsSpan())
                        foreach (ref var list in group.SubLists.AsSpan())
                            foreach (ref var leve in list.Leves.AsSpan())
                                offered.Add(leve.LeveId);
            }
            catch (Exception ex)
            {
                _log($"Leve list read failed: {ex.GetType().Name}: {ex.Message}");
            }
            return offered;
        }
    }

    public ushort SelectedLeve
    {
        get
        {
            try
            {
                var agent = AgentLeveQuest.Instance();
                return agent == null ? (ushort)0 : (ushort)agent->LeveRowId;
            }
            catch
            {
                return 0;
            }
        }
    }

    public bool ShowJobTab(uint classJobId, int leveLevel)
    {
        try
        {
            var unit = Window(ListWindow);
            if (unit == null) return false;
            var gatherer = classJobId is >= 16 and <= 18;
            var kind = Radio(unit, gatherer ? (leveLevel < 60 ? 10u : 12u) : leveLevel < 60 ? 11u : 13u);
            if (kind == null) return false;
            if (!kind->IsSelected) { Press(unit, kind); return false; }
            var job = Radio(unit, gatherer ? classJobId - 1 : classJobId + 7);
            if (job == null) return false;
            if (!job->IsSelected) { Press(unit, job); return false; }
            return true;
        }
        catch (Exception ex)
        {
            _log($"Leve tab failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public void SelectLeve(ushort leveId)
    {
        try
        {
            var unit = Window(ListWindow);
            var handler = Handler();
            if (unit == null || handler == null || handler->SheetWaiter != null) return;
            var values = stackalloc AtkValue[3];
            values[0].SetInt(13);
            values[1].SetInt(0);
            values[2].SetUInt(leveId);
            unit->FireCallback(3, values, true);
        }
        catch (Exception ex)
        {
            _log($"Leve select failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void AcceptLeve(ushort leveId)
    {
        try
        {
            var unit = Window(DetailWindow);
            if (unit == null) return;
            var values = stackalloc AtkValue[2];
            values[0].SetInt(3);
            values[1].SetInt(leveId);
            unit->FireCallback(2, values, true);
        }
        catch (Exception ex)
        {
            _log($"Leve accept failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void CloseLeveList()
    {
        try
        {
            var unit = Window(ListWindow);
            if (unit != null) unit->FireCallbackInt(-1);
        }
        catch (Exception ex)
        {
            _log($"Leve list close failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public IReadOnlyList<string> TradecraftMenuTexts => _menuTexts ??= MenuTexts(3, 16);

    public IReadOnlyList<string> FieldcraftMenuTexts => _fieldMenuTexts ??= MenuTexts(2, 15);

    public IReadOnlyList<string> RewardMenuTexts => _rewardMenuTexts ??= MenuTexts(13);

    private IReadOnlyList<string>? _rewardMenuTexts;

    private IReadOnlyList<string> MenuTexts(params uint[] rows)
    {
        var texts = new List<string>();
        try
        {
            var sheet = _data.GetExcelSheet<RawRow>(name: "leve/GuildleveAssignment");
            foreach (var row in rows)
            {
                var text = sheet.GetRowOrDefault(row)?.ReadStringColumn(1).ExtractText() ?? string.Empty;
                if (text.Length > 0) texts.Add(text);
            }
        }
        catch (Exception ex)
        {
            _log($"Leve menu text failed to load: {ex.GetType().Name}: {ex.Message}");
        }
        return texts;
    }

    private AtkUnitBase* Window(string name)
    {
        var addon = _gameGui.GetAddonByName(name);
        return addon.IsNull || !addon.IsVisible ? null : (AtkUnitBase*)addon.Address;
    }

    private static AtkComponentRadioButton* Radio(AtkUnitBase* unit, uint nodeId)
    {
        var node = unit->GetNodeById(nodeId);
        if (node == null || (int)node->Type < 1000) return null; // not a component node
        return (AtkComponentRadioButton*)((AtkComponentNode*)node)->Component;
    }

    /// <summary>
    /// Click a tab, then mark it selected: the click is what loads the tab's list, and the mark is
    /// what this window's own buttons read back.
    /// </summary>
    private static void Press(AtkUnitBase* unit, AtkComponentRadioButton* button)
    {
        if (!button->IsEnabled) return;
        if (!AtkClick.Node(unit, button->OwnerNode)) return;
        button->IsSelected = true;
        button->SetActive();
    }

    private static GuildleveAssignmentEventHandler* Handler()
    {
        var framework = EventFramework.Instance();
        if (framework == null) return null;
        foreach (var pair in framework->EventHandlerModule.EventHandlerMap)
        {
            var handler = pair.Item2.Value;
            if (handler != null && (int)handler->Info.EventId.ContentId == AssignmentContent)
                return (GuildleveAssignmentEventHandler*)handler;
        }
        return null;
    }
}
