using Odysseus.Services.Paths;

namespace Odysseus.Tests;

/// <summary>
/// The cache may only ever save opening a file. Which path a quest gets has to come out the same
/// with it, without it, and with a broken one.
/// </summary>
public class PathTextCacheTests : IDisposable
{
    private readonly string _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ody-cache-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;

    public PathTextCacheTests()
    {
        _folder = System.IO.Path.Combine(_dir, "paths");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* the temp folder is cleaned up by Windows */ }
    }

    private string Cache => System.IO.Path.Combine(_folder, PathTextCache.FileName);

    private string FileOf(ushort id) => System.IO.Path.Combine(_folder, $"{id}.json");

    private void Put(ushort id, string name) =>
        new PathStore(_folder).Save(new QuestPath { QuestId = id, Name = name, FormatVersion = QuestPath.CurrentFormatVersion });

    private void PutAll(ushort count, Func<ushort, string> name)
    {
        var store = new PathStore(_folder);
        for (ushort id = 1; id <= count; id++)
            store.Save(new QuestPath { QuestId = id, Name = name(id), FormatVersion = QuestPath.CurrentFormatVersion });
        _ = new PathStore(_folder).Count; // so there is a cache, as after any ordinary load
    }

    /// <summary>
    /// Change what a file says but not its size or time: the listing cannot tell. Whoever still
    /// answers with the old text did not open it. (The releases are tested on Linux, where file
    /// locks work differently, so a lock would be a weaker proof.)
    /// </summary>
    private void SwapUnseen(ushort id, string from, string to)
    {
        Assert.Equal(from.Length, to.Length);
        var time = File.GetLastWriteTimeUtc(FileOf(id));
        var text = File.ReadAllText(FileOf(id));
        Assert.Contains(from, text);
        File.WriteAllText(FileOf(id), text.Replace(from, to));
        File.SetLastWriteTimeUtc(FileOf(id), time);
    }

    private static string? NameIn(PathStore store, ushort id) => store.ForQuest(id)?.Name;

    [Fact]
    public void An_unchanged_file_is_not_opened_again()
    {
        Put(1, "One");
        Put(2, "Two");
        Assert.Equal(2, new PathStore(_folder).Count);

        SwapUnseen(1, "One", "Uno");
        SwapUnseen(2, "Two", "Dos");

        var logged = new List<string>();
        var store = new PathStore(_folder, logged.Add);
        Assert.Equal("One", NameIn(store, 1));
        Assert.Equal("Two", NameIn(store, 2));
        Assert.Equal(2, store.FromFolder);
        Assert.Contains(logged, m => m.Contains("0 of 2 file(s) opened"));
    }

    [Fact]
    public void An_edit_wins_whether_it_changes_the_time_or_only_the_size()
    {
        Put(1, "One");
        Put(2, "Two");
        Assert.Equal(2, new PathStore(_folder).Count);

        // Same length, later time.
        var time = File.GetLastWriteTimeUtc(FileOf(1));
        File.WriteAllText(FileOf(1), File.ReadAllText(FileOf(1)).Replace("One", "Uno"));
        File.SetLastWriteTimeUtc(FileOf(1), time.AddSeconds(1));

        // Another length, the very same time.
        time = File.GetLastWriteTimeUtc(FileOf(2));
        File.WriteAllText(FileOf(2), File.ReadAllText(FileOf(2)).Replace("Two", "Two, edited"));
        File.SetLastWriteTimeUtc(FileOf(2), time);

        var store = new PathStore(_folder);
        Assert.Equal("Uno", NameIn(store, 1));
        Assert.Equal("Two, edited", NameIn(store, 2));
    }

    [Fact]
    public void An_older_copy_put_back_is_read_too()
    {
        Put(1, "New");
        Assert.Equal("New", NameIn(new PathStore(_folder), 1));

        // Restored from a backup: the time goes backwards.
        File.WriteAllText(FileOf(1), File.ReadAllText(FileOf(1)).Replace("New", "Old"));
        File.SetLastWriteTimeUtc(FileOf(1), DateTime.UtcNow.AddYears(-1));
        Assert.Equal("Old", NameIn(new PathStore(_folder), 1));
    }

    [Fact]
    public void Files_added_and_removed_are_noticed_by_a_reload()
    {
        Put(1, "One");
        Put(2, "Two");
        var store = new PathStore(_folder);
        Assert.Equal(2, store.Count);

        File.Delete(FileOf(1));
        Put(3, "Three");
        store.Reload();
        Assert.False(store.Has(1));
        Assert.Equal("Two", NameIn(store, 2));
        Assert.Equal("Three", NameIn(store, 3));
        Assert.Equal(2, PathTextCache.Read(_folder).Count); // the removed one is gone from the cache too
    }

    [Fact]
    public void Who_wins_is_decided_by_the_library_there_is_now_not_when_the_cache_was_written()
    {
        var pack = System.IO.Path.Combine(_dir, PathPack.FileName);
        PathPack.WriteFile(pack, [new QuestPath { QuestId = 1, Name = "Shipped", FormatVersion = QuestPath.CurrentFormatVersion }]);
        new PathStore(_folder).Save(new QuestPath
        {
            QuestId = 1, Name = "Mine, older", FormatVersion = QuestPath.CurrentFormatVersion - 1,
            // Only a step a later converter handles better makes an older path "outdated".
            Sequences = [new QuestSequence { Steps = [new QuestStep { Kind = StepKind.Craft, KindName = "Craft" }] }],
        });

        var logged = new List<string>();
        Assert.Equal("Shipped", NameIn(new PathStore(_folder, logged.Add, pack), 1));
        Assert.Equal("Shipped", NameIn(new PathStore(_folder, logged.Add, pack), 1)); // from the cache
        Assert.Equal(2, logged.Count(m => m.Contains("converted by an older build")));

        // No shipped library any more: the set-aside path is the only one, and is used, unopened.
        SwapUnseen(1, "Mine, older", "Mine, OTHER");
        var alone = new PathStore(_folder);
        Assert.Equal("Mine, older", NameIn(alone, 1));
        Assert.Equal(1, alone.OutdatedCount);
    }

    [Fact]
    public void A_hand_fix_still_wins_over_a_cached_path()
    {
        var fixes = System.IO.Path.Combine(_dir, "fixes");
        Put(1, "Mine");
        Assert.Equal("Mine", NameIn(new PathStore(_folder), 1));

        new PathStore(fixes).Save(new QuestPath { QuestId = 1, Name = "Fixed" });
        Assert.Equal("Fixed", NameIn(new PathStore(_folder, shippedFixes: fixes), 1));
    }

    [Fact]
    public void A_broken_cache_is_ignored_and_replaced()
    {
        Put(1, "One");
        Put(2, "Two");
        Assert.Equal(2, new PathStore(_folder).Count);
        var good = File.ReadAllBytes(Cache);

        foreach (var broken in new[] { [], "not a gzip stream"u8.ToArray(), good[..(good.Length / 2)], good[..^6] })
        {
            File.WriteAllBytes(Cache, broken);
            var store = new PathStore(_folder);
            Assert.Equal("One", NameIn(store, 1));
            Assert.Equal("Two", NameIn(store, 2));
            Assert.Equal(2, PathTextCache.Read(_folder).Count);
        }
    }

    [Fact]
    public void A_cache_that_cannot_be_written_changes_nothing_else()
    {
        Put(1, "One");
        if (File.Exists(Cache))
            File.Delete(Cache);
        Directory.CreateDirectory(Cache); // a folder in its place: the write has to fail

        var logged = new List<string>();
        Assert.Equal("One", NameIn(new PathStore(_folder, logged.Add), 1));
        Assert.Contains(logged, m => m.Contains("could not be written"));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void An_unreadable_path_is_reported_on_every_load_not_only_the_first()
    {
        Put(1, "One");
        File.WriteAllText(FileOf(2), "{ half a path");
        for (var load = 0; load < 2; load++)
        {
            var logged = new List<string>();
            Assert.Equal(1, new PathStore(_folder, logged.Add).Count);
            Assert.Contains(logged, m => m.Contains("2.json unreadable"));
            Assert.Contains(logged, m => m.Contains("1 stored path(s) unreadable"));
        }
    }

    [Fact]
    public void A_file_that_cannot_be_opened_costs_only_itself_and_is_tried_again()
    {
        PutAll(40, id => $"Quest {id}");
        File.Delete(Cache); // nothing to fall back on: every file has to be opened
        var logged = new List<string>();
        using (new FileStream(FileOf(7), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                File.ReadAllText(FileOf(7));
                return; // locks are not enforced on this file system: it cannot be made unopenable here
            }
            catch (IOException)
            {
                // Locked, as meant.
            }

            var store = new PathStore(_folder, logged.Add);
            Assert.Equal(39, store.Count);
            Assert.False(store.Has(7));
        }

        Assert.Contains(logged, m => m.Contains("7.json unreadable"));
        logged.Clear();
        Assert.Equal("Quest 7", NameIn(new PathStore(_folder, logged.Add), 7));
        Assert.Contains(logged, m => m.Contains("1 of 40 file(s) opened"));
    }

    [Fact]
    public void Two_files_for_one_quest_settle_the_same_way_however_they_were_read()
    {
        // Enough files that they are really read side by side; every quest has two, so a race would show.
        PutAll(150, id => $"A{id}");
        for (ushort id = 1; id <= 150; id++)
        {
            File.WriteAllText(System.IO.Path.Combine(_folder, $"copy-{id}.json"),
                File.ReadAllText(FileOf(id)).Replace($"A{id}", $"B{id}"));
        }

        for (var load = 0; load < 4; load++)
        {
            if (load % 2 == 0)
                File.Delete(Cache); // read from the files, then from the cache, twice over

            // What the one-at-a-time code did: the last one the folder lists wins. Listed again each
            // time, because writing the cache changes the folder and not every system keeps its order.
            var expected = new Dictionary<ushort, string>();
            foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                var copy = name.StartsWith("copy-", StringComparison.Ordinal);
                var id = ushort.Parse(copy ? name[5..] : name);
                expected[id] = (copy ? "B" : "A") + id;
            }

            var store = new PathStore(_folder);
            Assert.Equal(expected, store.All.ToDictionary(p => p.QuestId, p => p.Name));
        }
    }

    [Fact]
    public void The_path_files_themselves_are_never_touched()
    {
        Put(1, "One");
        Put(2, "Two");
        var before = Directory.GetFiles(_folder, "*.json").ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
        _ = new PathStore(_folder).Count;
        _ = new PathStore(_folder).Count;
        var after = Directory.GetFiles(_folder, "*.json").ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
        Assert.Equal(before, after);
    }

    [Fact]
    public void The_text_comes_back_exactly()
    {
        // 0x2028 is a line separator: some readers break a line on it, and this must not.
        var text = "{\r\n  \"Name\": \"Saint Mocianne's\",\n\t<&>" + (char)0x2028 + (char)0xE9 + (char)0x3042 + "\r\n}\r\n";
        Assert.Null(PathTextCache.Write(_folder, [new PathTextCache.Entry("7.json", 12, 34, text)]));
        Assert.Equal(new PathTextCache.Entry("7.json", 12, 34, text), PathTextCache.Read(_folder)["7.json"]);
    }
}
