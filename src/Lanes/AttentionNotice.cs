using System.Drawing;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// A short, click-through label next to the window the user has just landed on.
// Shown by the adapter, so the tray never parses or logs client-supplied text.
sealed class AttentionNotice : Form
{
    readonly AgentAttention _note;
    readonly bool _light;
    readonly float _scale;
    readonly Font _heading, _body;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 75 };
    readonly Rectangle _title, _instruction;
    int Px(int units) => (int)Math.Round(units * _scale);
    const TextFormatFlags Line = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

    public static void ShowFor(IntPtr window, AgentAttention note)
    {
        var thread = new Thread(() =>
        {
            using var form = new AttentionNotice(window, note);
            if (GetForegroundWindow() == window) Application.Run(form);
        }) { IsBackground = true, Name = "Lanes attention" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    AttentionNotice(IntPtr window, AgentAttention note)
    {
        _note = note;
        _light = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is 1;
        _scale = Math.Max(96, GetDpiForWindow(window)) / 96f;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = _light ? Color.FromArgb(249, 249, 250) : Color.FromArgb(36, 36, 40);
        ForeColor = _light ? Color.FromArgb(26, 26, 29) : Color.White;
        _heading = new Font(UiFont("Segoe UI Variable Text"), Px(15), FontStyle.Bold, GraphicsUnit.Pixel);
        _body = new Font(UiFont("Segoe UI Variable Text"), Px(14), GraphicsUnit.Pixel);
        var work = Screen.FromHandle(window).WorkingArea;
        int width = Math.Min(Px(410), work.Width - Px(32));
        int heading = TextRenderer.MeasureText(note.ThreadTitle, _heading, new Size(width - Px(66), 0),
            Line | TextFormatFlags.WordBreak).Height;
        _title = new Rectangle(Px(48), Px(14), width - Px(66), Math.Clamp(heading, Px(20), Px(82)));
        int height = TextRenderer.MeasureText(note.Reason, _body, new Size(width - Px(36), 0),
            Line | TextFormatFlags.WordBreak).Height;
        _instruction = new Rectangle(Px(18), _title.Bottom + Px(7), width - Px(36), Math.Clamp(height, Px(20), Px(80)));
        int total = _instruction.Bottom + Px(16);
        Bounds = new Rectangle(work.Right - width - Px(16), work.Bottom - total - Px(16), width, total);
        Opacity = 0.99; // layered + transparent lets clicks pass to the app
        int round = 2;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
        long start = Environment.TickCount64;
        _timer.Tick += (_, _) =>
        {
            long elapsed = Environment.TickCount64 - start;
            if (GetForegroundWindow() != window || Cloaked(window) || elapsed >= 8500) Close();
            else if (elapsed > 8200) Opacity = (8500 - elapsed) / 300.0;
        };
        _timer.Start();
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= (int)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
            return p;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var tag = _light ? Color.FromArgb(87, 62, 165) : Color.FromArgb(196, 176, 255);
        TextRenderer.DrawText(e.Graphics, "T3", _heading, new Rectangle(Px(18), _title.Top, Px(28), Px(24)), tag, Line);
        TextRenderer.DrawText(e.Graphics, _note.ThreadTitle, _heading, _title, ForeColor, Line | TextFormatFlags.WordBreak);
        TextRenderer.DrawText(e.Graphics, _note.Reason, _body, _instruction,
            _light ? Color.FromArgb(60, 60, 68) : Color.FromArgb(225, 225, 230), Line | TextFormatFlags.WordBreak);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _heading.Dispose(); _body.Dispose(); }
        base.Dispose(disposing);
    }
}
