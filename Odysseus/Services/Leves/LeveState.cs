using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace Odysseus.Services.Leves;

/// <summary>Where the character stands with leves, read from the game.</summary>
public interface ILeveState
{
    /// <summary>Leve allowances in hand.</summary>
    int Allowances { get; }

    /// <summary>When the next allowances arrive (UTC), or null when it cannot be read.</summary>
    DateTime? NextAllowancesUtc { get; }

    /// <summary>The leves in the journal.</summary>
    IReadOnlyList<ushort> Accepted { get; }

    /// <summary>The class's level, 0 when it has never been taken up.</summary>
    int JobLevel(uint classJobId);

    /// <summary>Experience still to earn before the class's next level; 0 when unknown or at the cap.</summary>
    long ExpToNextLevel(uint classJobId);

    /// <summary>The quest that opens this levemete is done (or the sheet names none).</summary>
    bool IsUnlocked(Levemete levemete);
}

/// <summary>
/// The real reader: <c>QuestManager</c> for allowances and the leves in the journal,
/// <c>PlayerState</c> for class levels. All live, nothing cached.
/// </summary>
public sealed unsafe class LeveState : ILeveState
{
    private readonly Quest.IQuestStateReader _quests;

    public LeveState(Quest.IQuestStateReader quests) => _quests = quests;

    /// <summary>The logged-in character's content id, 0 when nobody is — what per-character settings are kept under.</summary>
    public ulong CharacterId
    {
        get
        {
            try
            {
                var player = PlayerState.Instance();
                return player == null ? 0 : player->ContentId;
            }
            catch
            {
                return 0;
            }
        }
    }

    public int Allowances
    {
        get
        {
            try
            {
                var manager = QuestManager.Instance();
                return manager == null ? 0 : manager->NumLeveAllowances;
            }
            catch
            {
                return 0;
            }
        }
    }

    public DateTime? NextAllowancesUtc
    {
        get
        {
            try
            {
                var seconds = QuestManager.GetNextLeveAllowancesUnixTimestamp();
                return seconds <= 0 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
            catch
            {
                return null;
            }
        }
    }

    public IReadOnlyList<ushort> Accepted
    {
        get
        {
            var accepted = new List<ushort>();
            try
            {
                var manager = QuestManager.Instance();
                if (manager == null) return accepted;
                foreach (ref readonly var work in manager->LeveQuests)
                    if (work.LeveId != 0)
                        accepted.Add(work.LeveId);
            }
            catch
            {
                // an unreadable journal is an empty one; the runner re-reads every tick
            }
            return accepted;
        }
    }

    public int JobLevel(uint classJobId)
    {
        try
        {
            var player = PlayerState.Instance();
            return player == null ? 0 : player->GetClassJobLevel((int)classJobId, false);
        }
        catch
        {
            return 0;
        }
    }

    public long ExpToNextLevel(uint classJobId)
    {
        try
        {
            var player = PlayerState.Instance();
            if (player == null) return 0;
            return Math.Max(0L, (long)player->GetClassJobNeededExp((int)classJobId) - player->GetClassJobExp(classJobId));
        }
        catch
        {
            return 0;
        }
    }

    public bool IsUnlocked(Levemete levemete) => levemete.UnlockQuestId == 0 || _quests.IsComplete(levemete.UnlockQuestId);
}
