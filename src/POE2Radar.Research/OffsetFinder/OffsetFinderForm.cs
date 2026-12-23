using POE2Radar.Core.Game;

namespace POE2Radar.Research.OffsetFinder;

/// <summary>Scan, look at the result, save it for the overlay.</summary>
internal sealed class OffsetFinderForm : Form
{
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 4, 0) };
    private readonly Button _scan = new() { Text = "&Scan", AutoSize = true, MinimumSize = new Size(110, 32) };
    private readonly Button _save = new() { Text = "Save for &overlay", AutoSize = true, MinimumSize = new Size(140, 32), Enabled = false };
    private readonly Button _copy = new() { Text = "&Copy report", AutoSize = true, MinimumSize = new Size(110, 32), Enabled = false };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly string _path = OffsetOverrides.PathIn(AppContext.BaseDirectory);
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
        buttons.Controls.AddRange([_scan, _save, _copy]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_status);
        layout.Controls.Add(_list);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _scan;

        _status.Text = "Load into a zone or your hideout, then press Scan. Open the Atlas map first to include Atlas offsets.";
        _scan.Click += async (_, _) => await ScanAsync();
        _save.Click += (_, _) => SaveResult();
        _copy.Click += (_, _) => { Clipboard.SetText(OffsetFinderApp.Describe(_report!)); _status.Text = "Report copied."; };
    }

    private async Task ScanAsync()
    {
        _scan.Enabled = _save.Enabled = _copy.Enabled = false;
        _list.Items.Clear();
        try
        {
            var progress = new Progress<string>(text => { if (!_scan.Enabled) _status.Text = text; });
            _report = await Task.Run(() => OffsetFinderApp.Scan(((IProgress<string>)progress).Report));
            ShowReport(_report);
        }
        catch (Exception ex)
        {
            _report = null;
            _status.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            _scan.Enabled = true;
            _save.Enabled = _report?.CanSave == true;
            _copy.Enabled = _report is not null;
        }
    }

    private void ShowReport(FindReport report)
    {
        _status.Text = OffsetFinderApp.Summary(report);
        _list.BeginUpdate();
        foreach (var o in report.Offsets.OrderByDescending(o => o.Changed).ThenBy(o => o.Usable).ThenBy(o => o.Name, StringComparer.Ordinal))
        {
            var result = o.State switch
            {
                FindState.NotFound => "Not found",
                FindState.NeedsAtlas => "Open the Atlas",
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

    private void SaveResult()
    {
        try
        {
            OffsetFinderApp.Save(_report!, _path);
            _status.Text = $"Saved to {_path}. Restart the overlay to use it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = $"Could not save to {_path}: {ex.Message}";
        }
    }
}
