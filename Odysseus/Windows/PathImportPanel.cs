#if DEBUG
using System;
using System.IO;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Odysseus.Services.Paths;

namespace Odysseus.Windows;

/// <summary>
/// Import and Export, at the bottom of the Quest Paths settings. <b>Dev builds only</b>: importing is
/// the developer's job. What is converted here goes into <c>Assets/paths.pak</c>, every release
/// carries that, and nobody running a release has anything to import.
/// </summary>
public sealed class PathImportPanel
{
    private readonly PathStore _pathStore;
    private readonly string _defaultBundlePath;
    private readonly string? _packTarget;
    private string _bundlePath;
    private string _status = string.Empty;

    /// <param name="packTarget">Where Export writes, or null when not running from a source tree.</param>
    public PathImportPanel(PathStore pathStore, string defaultBundlePath, string? packTarget)
    {
        _pathStore = pathStore;
        _defaultBundlePath = defaultBundlePath;
        _bundlePath = defaultBundlePath;
        _packTarget = packTarget;
    }

    public void Draw()
    {
        ImGui.Separator();
        ImGui.TextColored(OdysseusTheme.TextSecondary, "Import and export (dev build only)");
        ImGui.TextWrapped(
            "Import converts the quest paths in this machine's Questionable bundle. Export writes them into " +
            "the library that every release carries.");

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputText("##bundle", ref _bundlePath, 512);
        var exists = File.Exists(_bundlePath);
        if (!exists)
            ImGui.TextColored(OdysseusTheme.StatusYellow, "Bundle not found at that path.");
        if (_bundlePath != _defaultBundlePath && ImGui.SmallButton("Use default location"))
            _bundlePath = _defaultBundlePath;

        ImGui.Spacing();
        using (ImRaii.Disabled(!exists))
        {
            if (ImGui.Button("Import Main Scenario only"))
                RunImport(folder => folder.Contains("/MSQ", StringComparison.OrdinalIgnoreCase));
            ImGui.SameLine();
            if (ImGui.Button("Import everything"))
                RunImport(null);
        }
        OdysseusTheme.HelpMarker(
            "MSQ only is ~1,000 quests and is all v1 runs. Everything is ~4,700; harmless, just more files.");

        // Only where there is a source tree to write into — see PathPack.SourceAssetPath. This is
        // how the library gets from one dev client to every account: pack it here, commit it, and
        // the next build carries it.
        if (_packTarget is not null)
        {
            ImGui.Spacing();
            if (ImGui.Button("Export as one file"))
            {
                try
                {
                    _pathStore.Pack(_packTarget);
                    var size = new FileInfo(_packTarget).Length / 1024d / 1024d;
                    _status = $"Packed {_pathStore.Count} paths into {_packTarget} ({size:F2} MB). " +
                              "Commit it and the next release carries it. If it came from a new bundle, " +
                              "update the bundle id, date and quest count in NOTICE.md.";
                }
                catch (Exception ex)
                {
                    _status = $"Pack failed: {ex.Message}";
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join('\u000A',
                    "Writes everything loaded here into the build's asset folder as one file.",
                    "Shown only in a build running from its own source tree.",
                    _packTarget));
        }

        if (_status.Length > 0)
        {
            ImGui.Spacing();
            ImGui.TextWrapped(_status);
        }
    }

    private void RunImport(Func<string, bool>? filter)
    {
        try
        {
            var report = _pathStore.ImportBundle(_bundlePath, filter);
            _status = report.ToString();
            if (report.Errors.Count > 0)
                _status += "\nFirst errors: " + string.Join("; ", report.Errors.GetRange(0, Math.Min(3, report.Errors.Count)));
        }
        catch (Exception ex)
        {
            _status = $"Import failed: {ex.Message}";
        }
    }
}
#endif
