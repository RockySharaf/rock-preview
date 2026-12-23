using System.Diagnostics;
using System.Globalization;
using System.Text;
using Anything.Core;
using Anything.Interop;

namespace Anything;

internal enum ExportFormat { Efu = 0, Csv = 1, Txt = 2 }

/// <summary>File > Export: Everything file lists (.efu), CSV of the visible columns, or plain text full paths.</summary>
internal static class ResultExporter
{
    /// <summary>So many rows are read from the index, checked and written at a time.</summary>
    const int Chunk = 1000;

    /// <summary>
    /// Writes the results to <paramref name="path"/> on a thread of its own, a thousand rows at a time: there can be
    /// millions. The file there is replaced once the new one is complete (<see cref="WholeFile"/>). Ids mean the same files
    /// only while the index has the <paramref name="generation"/> the results came from (a Compact on another thread
    /// renumbers them), so each thousand is checked before it is written. <paramref name="contentText"/> gives the Matching
    /// text column of a CSV, each file's line from the text index; null when the results didn't look inside files. The CSV
    /// then holds document text. <paramref name="progress"/> hears how many results are done, a few times a second. Exit
    /// waits until it has ended (stopped then, it still tidies up after itself), automatic updates until it is done.
    /// Returns how many rows were written.
    /// </summary>
    public static Task<int> ExportAsync(string path, ExportFormat format, FileIndex index, int[] ids, IReadOnlyList<ColumnDef> columns,
        Func<string, string>? contentText, long generation, IProgress<int>? progress, CancellationToken cancel)
    {
        var hold = ShellProcessReference.Hold();
        return Task.Factory.StartNew(() =>
        {
            using (hold)
            {
                int written = 0;
                WholeFile.Write(path, file => written = Write(file, format, index, ids, columns, contentText, generation, progress, cancel), cancel);
                return written;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    static int Write(Stream file, ExportFormat format, FileIndex index, int[] ids, IReadOnlyList<ColumnDef> columns,
        Func<string, string>? contentText, long generation, IProgress<int>? progress, CancellationToken cancel)
    {
        using var w = new StreamWriter(file, new UTF8Encoding(true));
        // Same layout Everything writes: FILETIME integers for dates, decimal attribute flags.
        if (format == ExportFormat.Efu) w.WriteLine("Filename,Size,Date Modified,Date Created,Attributes");
        else if (format == ExportFormat.Csv) w.WriteLine(string.Join(',', columns.Select(c => Quote(c.Title))));
        var disk = new DiskAccessDates();
        var rows = new List<(string Path, string?[] Cells)>(Chunk);
        int written = 0;
        long told = Environment.TickCount64;
        for (int at = 0; at < ids.Length; at += Chunk)
        {
            rows.Clear();
            try
            {
                foreach (int id in ids.AsSpan(at, Math.Min(Chunk, ids.Length - at)))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (index.IsAlive(id)) rows.Add(Read(format, index, id, columns, disk));
                }
            }
            catch (Exception e) when (e is IndexOutOfRangeException or NullReferenceException or ArgumentException && !index.StillAt(generation)) { }
            // Checked after they were read: these may be other files by now.
            if (!index.StillAt(generation)) throw new InvalidOperationException("The results changed while they were exported. Export them again.");
            foreach (var (path, cells) in rows)
            {
                cancel.ThrowIfCancellationRequested();
                for (int i = 0; i < cells.Length; i++)
                {
                    if (i > 0) w.Write(',');
                    w.Write(cells[i] ?? Quote(contentText != null && path.Length > 0 ? contentText(path) : ""));
                }
                w.WriteLine();
            }
            written += rows.Count;
            if (Environment.TickCount64 - told < 200) continue;
            told = Environment.TickCount64;
            progress?.Report(Math.Min(at + Chunk, ids.Length));
        }
        return written;
    }

    /// <summary>One result as the cells of its line; a CSV's Matching text cell is null, looked up as the line is written.</summary>
    static (string Path, string?[] Cells) Read(ExportFormat format, FileIndex index, int id, IReadOnlyList<ColumnDef> columns, DiskAccessDates disk)
    {
        if (format == ExportFormat.Csv)
        {
            var row = Row.Build(index, id);
            return (row.FullPath, CsvCells(index, id, row, columns, disk));
        }
        string path = index.GetFullPath(id);
        if (format != ExportFormat.Efu) return (path, [path]);
        long size = index.IsDirectory(id) ? -1 : index.Size(id);
        return (path, [Quote(path), Number(size, size >= 0), Number(index.Modified(id)), Number(index.Created(id)),
            ((int)index.Attributes(id)).ToString(CultureInfo.InvariantCulture)]);

        static string Number(long value, bool? known = null) => known ?? value > 0 ? value.ToString(CultureInfo.InvariantCulture) : "";
    }

    static string?[] CsvCells(FileIndex index, int id, Row row, IReadOnlyList<ColumnDef> columns, DiskAccessDates disk)
    {
        var cells = new string?[columns.Count];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = columns[i].Key switch
            {
                // Machine-friendly values for CSV: raw bytes and sortable local timestamps.
                "size" => row.Size < 0 ? "" : row.Size.ToString(CultureInfo.InvariantCulture),
                "date_modified" => IsoDate(index.Modified(id)),
                "date_created" => IsoDate(index.Created(id)),
                "date_accessed" => IsoDate(index.Accessed(id) is not 0 and var indexed ? indexed : disk.Read(row.FullPath)),
                "date_recently_changed" => IsoDate(row.RecentChange),
                "run_count" => row.RunCount > 0 ? row.RunCount.ToString(CultureInfo.InvariantCulture) : "",
                "date_run" => IsoDate(row.LastRun),
                "content" => null,
                _ => Quote(row.Text(columns[i])),
            };
        return cells;
    }

    /// <summary>
    /// Dates accessed that aren't indexed, read from the disk now (an export waits for them). A share that took seconds to
    /// say nothing isn't asked again: its dates stay empty, rather than every file on it taking as long.
    /// </summary>
    sealed class DiskAccessDates
    {
        static readonly TimeSpan TooLong = TimeSpan.FromSeconds(5);
        readonly HashSet<string> _silent = new(StringComparer.OrdinalIgnoreCase);

        public long Read(string path)
        {
            string root = Path.GetPathRoot(path) ?? "";
            if (_silent.Contains(root)) return 0;
            var took = Stopwatch.StartNew();
            long date = 0;
            try { date = File.GetLastAccessTimeUtc(path).ToFileTimeUtc(); } // 1601 (0) when it is gone
            catch (Exception) { }
            if (date <= 0 && took.Elapsed >= TooLong) _silent.Add(root);
            return date;
        }
    }

    static string IsoDate(long ft)
    {
        if (ft <= 0) return "";
        try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }
        catch (ArgumentOutOfRangeException) { return ""; }
    }

    static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
