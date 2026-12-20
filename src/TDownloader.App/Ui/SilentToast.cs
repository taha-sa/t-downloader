using System.Drawing.Drawing2D;

namespace TDownloader.App.Ui;

/// <summary>
/// Ekranın sağ alt köşesinde açılan, odak çalmayan ve sıfır Windows sesi çıkaran hafif koyu temalı bildirim.
/// </summary>
public sealed class SilentToast : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int MaxVisible = 3;
    private const int MarginPx = 12;
    private const int GapPx = 8;

    private static Control? _owner;
    private static SynchronizationContext? _sync;
    private static readonly List<SilentToast> Active = new();

    private readonly string _baseTitle;
    private int _count = 1;
    private Action? _onClick;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Color _accent;
    private readonly Label _titleLbl;
    private readonly Label _bodyLbl;
    private readonly Label _closeLbl;
    private bool _hovered;

    public static void Init(Control owner)
    {
        _owner = owner;
        _sync = SynchronizationContext.Current;
    }

    public static void Show(string title, string subtitle, Action? onClick = null, int durationMs = 3500, Color? accentColor = null)
    {
        void ShowOnUi()
        {
            if (_owner is { IsDisposed: true }) return;
            try
            {
                var existing = Active.FirstOrDefault(t => !t.IsDisposed && string.Equals(t._baseTitle, title, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing._count++;
                    existing._titleLbl.Text = $"{existing._baseTitle} ({existing._count})";
                    existing._bodyLbl.Text = subtitle;
                    existing._onClick = onClick;
                    existing.Cursor = onClick != null ? Cursors.Hand : Cursors.Default;
                    existing._titleLbl.Cursor = existing.Cursor;
                    existing._bodyLbl.Cursor = existing.Cursor;
                    existing._timer.Stop();
                    existing._timer.Interval = Math.Max(800, durationMs);
                    existing._timer.Start();
                    return;
                }

                while (Active.Count >= MaxVisible)
                {
                    var oldest = Active[0];
                    Active.RemoveAt(0);
                    if (!oldest.IsDisposed) oldest.Close();
                }

                var toast = new SilentToast(title, subtitle, onClick, durationMs, accentColor ?? Theme.Accent);
                Active.Add(toast);
                toast.FormClosed += (_, _) =>
                {
                    Active.Remove(toast);
                    Restack();
                };
                Restack();
                toast.Show();
            }
            catch { }
        }

        if (_owner != null && !_owner.IsDisposed && _owner.IsHandleCreated)
        {
            if (_owner.InvokeRequired)
            {
                try { _owner.BeginInvoke((Action)ShowOnUi); } catch (InvalidOperationException) { }
            }
            else ShowOnUi();
        }
        else if (_sync != null)
        {
            try { _sync.Post(_ => ShowOnUi(), null); } catch { }
        }
    }

    public static void CloseAll()
    {
        foreach (var t in Active.ToList())
        {
            try { if (!t.IsDisposed) t.Close(); } catch { }
        }
        Active.Clear();
    }

    private static void Restack()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int bottom = area.Bottom - MarginPx;
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            var t = Active[i];
            if (t.IsDisposed) continue;
            int x = area.Right - t.Width - MarginPx;
            int y = bottom - t.Height;
            t.Location = new Point(x, y);
            bottom = y - GapPx;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    private SilentToast(string title, string subtitle, Action? onClick, int durationMs, Color accent)
    {
        _baseTitle = title;
        _onClick = onClick;
        _accent = accent;

        float s = Dlu.Scale;
        int w = (int)Math.Round(300 * s);
        int h = (int)Math.Round(56 * s);
        int barW = Math.Max(3, (int)Math.Round(3 * s));
        int padX = (int)Math.Round(12 * s);
        int closeW = (int)Math.Round(22 * s);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(w, h);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Cursor = onClick != null ? Cursors.Hand : Cursors.Default;

        _titleLbl = new Label
        {
            Text = title,
            Font = Theme.UiFont(8.5f, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            Bounds = new Rectangle(barW + padX, (int)Math.Round(9 * s), w - barW - padX - closeW - 4, (int)Math.Round(18 * s)),
            Cursor = onClick != null ? Cursors.Hand : Cursors.Default,
        };

        _bodyLbl = new Label
        {
            Text = subtitle,
            Font = Theme.UiFont(8f, FontStyle.Regular),
            ForeColor = Theme.TextDim,
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            Bounds = new Rectangle(barW + padX, (int)Math.Round(29 * s), w - barW - padX - (int)Math.Round(10 * s), (int)Math.Round(18 * s)),
            Cursor = onClick != null ? Cursors.Hand : Cursors.Default,
        };

        _closeLbl = new Label
        {
            Text = "×",
            Font = Theme.UiFont(10f, FontStyle.Regular),
            ForeColor = Theme.TextDim,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(w - closeW - 2, 4, closeW, (int)Math.Round(18 * s)),
            Cursor = Cursors.Hand,
        };
        _closeLbl.Click += (_, _) => Close();
        _closeLbl.MouseEnter += (_, _) => { _hovered = true; _closeLbl.ForeColor = Theme.Text; };
        _closeLbl.MouseLeave += (_, _) => { _closeLbl.ForeColor = Theme.TextDim; UpdateHoverState(); };

        void WireClick(Control c)
        {
            c.Click += (_, _) =>
            {
                var cb = _onClick;
                Close();
                try { cb?.Invoke(); } catch { }
            };
            c.MouseEnter += (_, _) => { _hovered = true; Invalidate(); };
            c.MouseLeave += (_, _) => { UpdateHoverState(); Invalidate(); };
        }

        WireClick(this);
        WireClick(_titleLbl);
        WireClick(_bodyLbl);

        Controls.Add(_titleLbl);
        Controls.Add(_bodyLbl);
        Controls.Add(_closeLbl);

        _timer = new System.Windows.Forms.Timer { Interval = Math.Max(800, durationMs) };
        _timer.Tick += (_, _) =>
        {
            if (!_hovered && !IsDisposed)
            {
                _timer.Stop();
                Close();
            }
        };
        _timer.Start();
    }

    private void UpdateHoverState()
    {
        if (IsDisposed) return;
        _hovered = ClientRectangle.Contains(PointToClient(Cursor.Position));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;
        using (var bg = new SolidBrush(_hovered ? Theme.Surface : Theme.Bg))
            g.FillRectangle(bg, ClientRectangle);
        int barW = Math.Max(3, (int)Math.Round(3 * Dlu.Scale));
        using (var bar = new SolidBrush(_accent))
            g.FillRectangle(bar, 0, 0, barW, Height);
        using (var pen = new Pen(Theme.Border))
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
