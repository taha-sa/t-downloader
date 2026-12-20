using TDownloader.App.Ui;
using TDownloader.Core.Downloads;
using TDownloader.Core.Localization;
using TDownloader.Core.Queue;
using TDownloader.Core.Util;

namespace TDownloader.App.Forms;

/// <summary>
/// Toplu indirme ekleme penceresi: çok satırlı URL yapıştırma ve IDM tarzı joker (wildcard) genişletme
/// (ör. https://host/file_[01-20].zip veya [a-z]).
/// </summary>
public sealed class BatchAddDialog : DluForm
{
    private readonly DownloadManager _mgr;
    private readonly TextBox _input;
    private readonly ListBox _preview;
    private readonly Label _countLbl;
    private readonly DarkCombo _category;
    private readonly TextBox _folder;
    private readonly DarkCheck _startNow;
    private readonly Button _ok;
    private IReadOnlyList<string> _expanded = Array.Empty<string>();

    public IReadOnlyList<string> SelectedUrls => _expanded;
    public string? SaveFolder => string.IsNullOrWhiteSpace(_folder.Text) ? null : _folder.Text.Trim();
    public bool StartNow => _startNow.Checked;

    public BatchAddDialog(DownloadManager mgr, string? initialText = null)
    {
        _mgr = mgr;
        Text = "Toplu İndirme Ekle";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        SetClientDlu(320, 236);

        MakeLabel("URL'ler (her satıra bir tane) veya joker desen ([01-20], [a-z]):", 8, 8, 304, 10);
        _input = Add(new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            Text = initialText ?? ""
        }, 8, 20, 304, 56);

        _countLbl = MakeLabel("Önizleme (0 URL)", 8, 82, 220, 10);
        _countLbl.ForeColor = Theme.Accent;

        _preview = Add(new ListBox { IntegralHeight = false, HorizontalScrollbar = true }, 8, 94, 304, 68);

        MakeLabel(Strings.Category + ":", 8, 168, 52, 10);
        _category = Add(new DarkCombo { DropDownStyle = ComboBoxStyle.DropDownList }, 62, 166, 98, 14);
        _category.Items.Add("(Otomatik)");
        foreach (var cat in Categories.All) _category.Items.Add(CategoryLabels.Display(cat));
        _category.SelectedIndex = 0;

        MakeLabel(Strings.Save + ":", 8, 188, 52, 10);
        _folder = Add(new TextBox(), 62, 186, 224, 14);
        var btnBrowse = MakeButton("...", 290, 186, 22, 14);

        _startNow = Add(new DarkCheck { Text = Strings.StartDownload, Checked = true }, 8, 208, 160, 14);

        _ok = MakeButton("Ekle", 204, 210, 52, 16, DialogResult.OK);
        var cancel = MakeButton(Strings.Cancel, 260, 210, 52, 16, DialogResult.Cancel);
        AcceptButton = _ok;
        CancelButton = cancel;

        _input.TextChanged += (_, _) => UpdatePreview();
        _category.SelectedIndexChanged += (_, _) =>
        {
            if (_category.SelectedIndex <= 0) _folder.Text = "";
            else _folder.Text = _mgr.FolderForCategory(Categories.All[_category.SelectedIndex - 1]);
        };
        btnBrowse.Click += (_, _) =>
        {
            using var fb = new FolderBrowserDialog { SelectedPath = Directory.Exists(_folder.Text) ? _folder.Text : _mgr.Settings.SaveFolder };
            if (fb.ShowDialog(this) == DialogResult.OK) _folder.Text = fb.SelectedPath;
        };

        UpdatePreview();
    }

    private void UpdatePreview()
    {
        _expanded = BatchUrlExpander.ExpandLines(_input.Text);
        _countLbl.Text = $"Önizleme ({_expanded.Count} URL)";
        _preview.BeginUpdate();
        try
        {
            _preview.Items.Clear();
            foreach (var u in _expanded.Take(500)) _preview.Items.Add(u);
            if (_expanded.Count > 500) _preview.Items.Add($"... (+{_expanded.Count - 500} daha)");
        }
        finally { _preview.EndUpdate(); }
        _ok.Enabled = _expanded.Count > 0;
    }
}
