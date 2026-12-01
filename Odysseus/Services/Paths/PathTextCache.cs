using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Odysseus.Services.Paths;

/// <summary>
/// The text of every path file in a folder, kept together in one file beside them, so a load only
/// opens the path files that changed.
///
/// <para>
/// <b>Opening them is what was slow, not reading or parsing them.</b> Measured 2026-11-30 on a
/// folder of 4,096 files nobody had read for two days: 35.4s to open and close each one (8.6ms
/// apiece), then 0.8s to read them all. Odysseus took 44-48s to load on three clients, and Windows'
/// last-read times put 43.7s of one of those loads in that folder. Files opened a few minutes
/// earlier are quick, so a second load, or a timing taken after one, never shows it.
/// </para>
///
/// <para>
/// A file's size and last-write time come with the folder listing, without opening it, and an entry
/// is used only while both still match. It keeps the file's <b>text</b>, not the parsed path: the
/// text is parsed by the build that is running, so a cache written by another build (clients can
/// share a folder) can never hide a field that build did not know about. It is only ever a copy —
/// missing, damaged or unwritable, the path files are opened as before.
/// </para>
/// </summary>
public static class PathTextCache
{
    /// <summary>Not <c>.json</c>: everything that lists a path folder lists <c>*.json</c>.</summary>
    public const string FileName = "paths.cache";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // The text is full of quotes, and the default encoder turns each into a six-character escape.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <param name="File">The path file's name, without the folder.</param>
    /// <param name="Written">Its last-write time, in UTC ticks.</param>
    public sealed record Entry(string File, long Size, long Written, string Text)
    {
        /// <summary>The file is the one this text was read from, as far as the listing can tell.</summary>
        public bool Matches(FileInfo file) =>
            CanHold(file) && Size == file.Length && Written == file.LastWriteTimeUtc.Ticks;
    }

    /// <summary>
    /// A link's size and time are its own, not those of the file it points to, so a change there
    /// would go unseen: a link is always opened.
    /// </summary>
    public static bool CanHold(FileInfo file) => (file.Attributes & FileAttributes.ReparsePoint) == 0;

    /// <summary>By file name. Empty when there is no cache, or none that can be read.</summary>
    public static Dictionary<string, Entry> Read(string directory)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            var file = Path.Combine(directory, FileName);
            if (!File.Exists(file))
                return entries;

            // Shared for delete too, so another client can put a newer cache in its place meanwhile.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (JsonSerializer.Deserialize<Entry>(line, JsonOptions) is { File: not null, Text: not null } entry)
                    entries[entry.File] = entry;
            }

            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            // Damage is not trusted in part: every path file is opened, and the cache is written again.
            entries.Clear();
            return entries;
        }
    }

    /// <summary>Replace the cache. Null when it was written, otherwise why it could not be.</summary>
    public static string? Write(string directory, IEnumerable<Entry> entries)
    {
        var file = Path.Combine(directory, FileName);
        var temp = $"{file}.{Environment.ProcessId}.tmp";
        try
        {
            using (var stream = File.Create(temp))
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
            using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
            {
                foreach (var entry in entries)
                    writer.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
            }

            // In one step, so a client loading now reads the whole of the old one or of the new one.
            File.Move(temp, file, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { /* only a stray temp file */ }
            return ex.Message;
        }
    }
}
