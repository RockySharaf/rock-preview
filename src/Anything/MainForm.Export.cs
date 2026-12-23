using Anything.Core;

namespace Anything;

/// <summary>
/// File > Export: the results written to a file while the window goes on being used. How far it is shows in the status
/// bar, which has a Cancel for it, as the File menu does.
/// </summary>
internal sealed partial class MainForm
{
    /// <summary>A results list being written to a file, until it is done or stopped: one at a time in a window.</summary>
    sealed class RunningExport(string path, int total, MainForm window)
    {
        public readonly string Name = Path.GetFileName(path);
        public readonly CancellationTokenSource Stop = new();
        /// <summary>The window it shows in: another one once the one it was started in has closed (<see cref="HandOverExport"/>).</summary>
        public MainForm Window = window;
        public int Done;
        public string Status => $"Exporting: {Done:N0} of {total:N0}";
    }

    RunningExport? _export;
    ToolStripMenuItem _miExport = null!, _miStopExport = null!;
    readonly ToolStripStatusLabel _statusStopExport = new("Cancel") { IsLink = true, Visible = false, ToolTipText = "Stop exporting" };

    /// <summary>Export is for the results on screen; while one is being written it can only be stopped.</summary>
    void UpdateExportCommands()
    {
        _miExport.Enabled = !ExplorerShown && _export is null;
        _miStopExport.Visible = _statusStopExport.Visible = _export is not null;
    }

    async void Export()
    {
        if (ExplorerShown || _export is not null) return; // the results aren't on screen: what it would write is not what the user sees
        using var dlg = new SaveFileDialog
        {
            Title = "Export Result List",
            Filter = "Everything File List (*.efu)|*.efu|CSV (Comma delimited) (*.csv)|*.csv|Text (*.txt)|*.txt",
            FilterIndex = Math.Clamp(_app.Settings.LastExportType, 0, 2) + 1,
            FileName = "Untitled",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int type = dlg.FilterIndex - 1;
        _app.Settings.LastExportType = type;
        if (_ids.Length > 0 && !ResultsCurrent)
        {
            // Renumbered this moment (a compaction): the same files are about to show again, under other ids.
            MessageBox.Show(this, "The results are just being read again. Export them once they show.", "Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var columns = _list.Columns.Cast<ColumnHeader>().OrderBy(c => c.DisplayIndex).Select(c => (ColumnDef)c.Tag!).ToList();
        var ids = _ids;
        var index = _resultIndex ?? _app.IndexManager.Index;
        long generation = _resultIndex is null ? index.Generation : _resultGeneration;
        var export = _export = new RunningExport(dlg.FileName, ids.Length, this);
        UpdateExportCommands();
        UpdateStatusRight();
        string outcome = "Export cancelled";
        string? error = null;
        try
        {
            var progress = new Progress<int>(done =>
            {
                export.Done = done;
                if (!export.Window.IsDisposed) export.Window.UpdateStatusRight();
            });
            int written = await ResultExporter.ExportAsync(dlg.FileName, (ExportFormat)type, index, ids, columns, ContentExportText(), generation, progress, export.Stop.Token);
            outcome = $"Exported {written:N0} object{(written == 1 ? "" : "s")} to {export.Name}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }
        var window = export.Window;
        window._export = null;
        if (window.IsDisposed) return;
        window.UpdateExportCommands();
        window.UpdateStatusRight();
        if (error is null) window._statusRight.Text = outcome;
        else MessageBox.Show(window, $"Unable to export.\n\n{error}", "Export", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    void StopExport() => _export?.Stop.Cancel();

    /// <summary>Asked before a window that is closed, or Exit, ends an export that isn't done.</summary>
    bool MayStopExport()
        => _export is not { } export || MessageBox.Show(this, $"\"{export.Name}\" isn't completely exported yet. Stop exporting it?", "Export",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>
    /// Closing now would end an export that isn't done, and the user, asked, wants it finished. Not asked where the
    /// window only hides in the background, as the export goes on there, nor of a window Rock Preview closes itself (its
    /// last tab went to another window): the export goes on in another one.
    /// </summary>
    bool StaysForExport(CloseReason reason)
    {
        if (_export is null || _app.Exiting || reason != CloseReason.UserClosing) return false;
        if (ForceClose) { HandOverExport(); return false; }
        bool hides = _app.Settings.RunInBackground && !_app.Windows.Any(w => w != this && w.Visible);
        return !hides && !MayStopExport();
    }

    void HandOverExport()
    {
        if (_app.Windows.FirstOrDefault(w => w != this && !w.IsDisposed && w._export is null) is not { } other) return;
        (other._export, _export) = (_export, null);
        other._export!.Window = other;
        other.UpdateExportCommands();
        other.UpdateStatusRight();
    }
}
