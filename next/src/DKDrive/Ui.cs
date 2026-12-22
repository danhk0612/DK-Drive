using System.Runtime.InteropServices;
using System.Drawing.Drawing2D;

namespace DKDrive;

class Window : Form
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    protected static Color Gray(int n) => Color.FromArgb(n, n, n);
    protected static readonly Color Blue = Color.FromArgb(91, 162, 222);
    protected int Px(int n) => LogicalToDeviceUnits(n);
    protected readonly ToolTip Tips = new();
    public Window()
    {
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 11);
        BackColor = Gray(38);
        ForeColor = Gray(244);
        using var image = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(image)) DrawDrive(g, true);
        var handle = image.GetHicon();
        using var icon = Icon.FromHandle(handle);
        Icon = (Icon)icon.Clone();
        DestroyIcon(handle);
    }

    protected override void OnLoad(EventArgs e)
    {
        // Apply the design DPI after derived windows have added their controls.
        // Scaling an empty base window consumes the initial DPI change too early.
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        base.OnLoad(e);
        if (DeviceDpi != 96 && StartPosition is FormStartPosition.CenterScreen or FormStartPosition.CenterParent)
        {
            // The initial position was computed using the unscaled window.
            var work = Screen.FromControl(this).WorkingArea;
            var area = StartPosition == FormStartPosition.CenterParent && Owner != null ? Owner.Bounds : work;
            int x = area.Left + (area.Width - Width) / 2;
            int y = area.Top + (area.Height - Height) / 2;
            Location = new(Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - Width)),
                Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - Height)));
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, 4);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Tips.Dispose();
        base.Dispose(disposing);
    }

    protected static void DrawDrive(Graphics g, bool on)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var top = new SolidBrush(on ? Color.FromArgb(209, 218, 230) : Gray(88));
        using var link = new Pen(on ? Color.DodgerBlue : Color.FromArgb(45, 75, 90), 3);
        using var edge = new Pen(on ? Gray(181) : Gray(76), 1.5f);
        g.FillPolygon(top, new Point[] { new(2, 12), new(8, 4), new(24, 4), new(30, 12) });
        g.FillRectangle(Brushes.DarkSlateGray, 2, 12, 28, 9);
        g.DrawRectangle(edge, 2, 12, 28, 9);
        g.FillEllipse(on ? Brushes.LimeGreen : Brushes.DarkOliveGreen, 5, 15, 4, 4);
        g.DrawLine(edge, 1, 28, 31, 28);
        g.DrawLine(link, 16, 22, 16, 28);
        g.DrawRectangle(link, 12, 27, 8, 2);
    }

    protected static Label Caption(string text) => new()
    {
        Text = text,
        TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true,
        UseMnemonic = false,
        Margin = Padding.Empty
    };
    protected static Button Btn(string text, EventHandler? click = null, bool flat = false)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = flat ? Color.Transparent : Gray(57),
            ForeColor = Gray(244),
            Margin = Padding.Empty,
            UseVisualStyleBackColor = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Gray(69);
        b.FlatAppearance.MouseDownBackColor = Gray(80);
        b.Paint += (_, e) =>
        {
            // Windows draws disabled flat-style button text in black on this dark background.
            if (!b.Enabled && !flat)
            {
                e.Graphics.Clear(Gray(45));
                TextRenderer.DrawText(e.Graphics, b.Text, b.Font, b.ClientRectangle, Gray(174),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
            if (!b.Focused && flat) return;
            int w = b.Focused ? b.LogicalToDeviceUnits(2) : 1;
            using var pen = new Pen(b.Focused ? Blue : Gray(70), w);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawRoundedRectangle(pen, new Rectangle(w / 2, w / 2, b.Width - w, b.Height - w), new Size(5, 5));
        };
        if (click != null) b.Click += click;
        return b;
    }
    protected static HintBox Input(string hint = "") => new()
    {
        Hint = hint,
        BackColor = Gray(51),
        ForeColor = Gray(247),
        BorderStyle = BorderStyle.FixedSingle
    };
}

// System cue text is too dark on a charcoal edit control.
sealed class HintBox : TextBox
{
    string hint = "";
    [System.ComponentModel.DefaultValue("")]
    internal string Hint { get => hint; set { hint = value; Invalidate(); } }
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if ((m.Msg != 0xF && m.Msg != 0x318) || Focused || TextLength != 0 || string.IsNullOrEmpty(hint)) return;
        using var g = m.Msg == 0x318 ? Graphics.FromHdc(m.WParam) : CreateGraphics();
        TextRenderer.DrawText(g, hint, Font, ClientRectangle, Color.FromArgb(192, 192, 192),
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
