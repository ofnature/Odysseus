using Odysseus.Services.Paths;

namespace Odysseus.Tests;

/// <summary>
/// The library that goes out with the next release. Nobody running a release can import, so what is
/// wrong with it is wrong for everybody until the release after: it is checked here instead.
/// </summary>
public class ShippedLibraryTests
{
    // The build copies both here from Odysseus/Assets, the same way it puts them beside the DLL.
    private static readonly string Assets = System.IO.Path.Combine(AppContext.BaseDirectory, PathPack.AssetFolder);
    private static readonly string Pack = System.IO.Path.Combine(Assets, PathPack.FileName);
    private static readonly string Fixes = System.IO.Path.Combine(Assets, "PathFixes");

    [Fact]
    public void Every_line_reads_and_no_quest_is_in_it_twice()
    {
        var problems = new List<string>();
        using var stream = File.OpenRead(Pack);
        var paths = PathPack.Read(stream, problems.Add).ToList();

        Assert.Empty(problems);
        Assert.True(paths.Count >= 4000, $"only {paths.Count} paths: was the library exported from a partial import?");
        Assert.Empty(paths.GroupBy(p => p.QuestId).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    /// <summary>Failing here means: in a dev build, Import everything, then Export, and commit paths.pak.</summary>
    [Fact]
    public void Nothing_in_it_needs_converting_again()
    {
        using var stream = File.OpenRead(Pack);
        var stale = PathPack.Read(stream).Where(p => p.NeedsReconvert).Select(p => p.QuestId).ToList();
        Assert.True(stale.Count == 0,
            $"{stale.Count} path(s) in {PathPack.FileName} were written by an older converter (e.g. {string.Join(", ", stale.Take(5))}). "
            + "In a dev build: Import everything, then Export as one file, and commit it.");
    }

    [Fact]
    public void A_new_install_with_no_paths_of_its_own_has_all_of_it_and_every_fix()
    {
        var log = new List<string>();
        var store = new PathStore(System.IO.Path.Combine(Assets, "no-such-folder"), log.Add, Pack, Fixes);

        Assert.True(store.Count >= 4000);
        Assert.Equal(store.Count, store.All.Count(p => p.Sequences.Count > 0)); // none of them empty
        Assert.Equal(0, store.FromFolder);
        Assert.Equal(0, store.OutdatedCount);
        Assert.Equal(Directory.GetFiles(Fixes, "*.json").Length, store.FromFixes); // each one read, and for its own quest
        Assert.Empty(log);
    }

    [Fact]
    public void The_import_controls_are_in_a_dev_build_and_not_in_a_release()
    {
        var panel = typeof(PathStore).Assembly.GetType("Odysseus.Windows.PathImportPanel");
#if DEBUG
        Assert.NotNull(panel);
#else
        Assert.Null(panel);
#endif
    }
}
