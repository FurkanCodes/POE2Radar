using POE2Radar.Core.Game;

namespace POE2Radar.Research.OffsetFinder;

/// <summary>Scans when it opens and saves what it finds; a running overlay takes it over within a second.</summary>
internal sealed class OffsetFinderForm : Form
{
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 4, 0) };
    private readonly Button _scan = new() { Text = "&Scan", AutoSize = true, MinimumSize = new Size(110, 32) };
    private readonly CheckBox _repeat = new() { Text = "&Keep scanning while I play", AutoSize = true, Margin = new Padding(12, 10, 3, 3) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10_000 };
    private readonly Button _copy = new() { Text = "&Copy report", AutoSize = true, MinimumSize = new Size(110, 32), Enabled = false };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly TextBox _missing = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, TabStop = false };
    private FindReport? _report;

    public OffsetFinderForm()
    {
        Text = "POE2Radar Offset Finder";
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(960, 640);
        MinimumSize = new Size(640, 400);
        StartPosition = FormStartPosition.CenterScreen;

        _list.Columns.Add("Offset", 270);
        _list.Columns.Add("Built in", 80);
        _list.Columns.Add("Found", 80);
        _list.Columns.Add("Result", 110);
        _list.Columns.Add("How it was recognised", 400);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(4) };
        buttons.Controls.AddRange([_scan, _copy, _repeat]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_status);
        layout.Controls.Add(_list);
        layout.Controls.Add(_missing);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _scan;

        _scan.Click += async (_, _) => await ScanAsync();
        _timer.Tick += async (_, _) => { if (_scan.Enabled) await ScanAsync(); };
        _repeat.CheckedChanged += (_, _) => _timer.Enabled = _repeat.Checked;
        Shown += async (_, _) => await ScanAsync();
        FormClosed += (_, _) => _timer.Dispose();
        _copy.Click += (_, _) => { Clipboard.SetText(OffsetFinderApp.Describe(_report!)); _status.Text = "Report copied."; };
    }

    private async Task ScanAsync()
    {
        _scan.Enabled = _copy.Enabled = false;
        try
        {
            var progress = new Progress<string>(text => { if (!_scan.Enabled) _status.Text = text; });
            _report = await Task.Run(() => OffsetFinderApp.Scan(((IProgress<string>)progress).Report));
            if (IsDisposed) return;
            var file = _report.CanSave ? Save(_report) : null;
            if (!_report.CanSave) _status.Text = OffsetFinderApp.Summary(_report);
            ShowReport(_report, file);
        }
        catch (Exception ex)
        {
            _report = null;
            _status.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            _scan.Enabled = true;
            _copy.Enabled = _report is not null;
        }
    }

    private void ShowReport(FindReport report, OffsetOverrides.OffsetFile? file)
    {
        var missing = OffsetFinderApp.Missing(report, file);
        _missing.Text = missing.Count == 0 ? "" : "Not checked yet, because it was not on screen. The overlay uses its built-in values for these. To check them, scan again after you:"
            + string.Concat(missing.Select(m => $"{Environment.NewLine}  • {m.Scene} ({m.Count})"));
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var o in report.Offsets.OrderByDescending(o => o.Changed).ThenBy(o => o.Usable).ThenBy(o => o.Name, StringComparer.Ordinal))
        {
            var result = o.State switch
            {
                FindState.NotFound => "Not found",
                FindState.NeedsScene when file?.Unchecked.Contains(o.Name) == false => "Found earlier",
                FindState.NeedsScene => "Not visible now",
                FindState.Likely => o.Changed ? "Moved (likely)" : "Same (likely)",
                _ => o.Changed ? "Moved" : "Same",
            };
            _list.Items.Add(new ListViewItem([o.Name, $"0x{o.BuiltIn:X}", o.Usable ? $"0x{o.Value:X}" : "", result, o.Evidence])
            {
                ForeColor = o.Changed ? Color.DarkBlue : o.State == FindState.NotFound ? Color.Firebrick : SystemColors.WindowText,
            });
        }
        _list.EndUpdate();
    }

    private OffsetOverrides.OffsetFile? Save(FindReport report)
    {
        _status.Text = OffsetFinderApp.Summary(report);
        OffsetOverrides.OffsetFile? file = null;
        foreach (var path in OffsetFinderApp.SavePaths())
        {
            try { file = OffsetFinderApp.Save(report, path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _status.Text += $" Could not save to {path}: {ex.Message}";
            }
        }
        if (file is not null) _status.Text += $" Saved at {DateTime.Now:T}; the overlay uses it right away.";
        return file;
    }
}
