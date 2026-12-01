using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class Program
{
    internal static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
    internal static readonly string State = Environment.GetEnvironmentVariable("INKLING_WIDGET_STATE") ??
        (File.Exists(Path.Combine(Root, "widget", "Dashboard.cs")) ? Path.Combine(Root, "state") :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InklingWidget", "state"));
    internal const string Title = "Local Models";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--backend")
        {
            try
            {
                var utf8 = new UTF8Encoding(false);
                Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8));
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
                new WidgetBackend().Run(args.Length == 2 && args[1] == "--once");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args.Length == 1 && args[0] == "--supervise")
        {
            InklingSupervisor.Supervise();
            return;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if ((args.Length == 2 || args.Length == 3) && (args[0] == "--snapshot" || args[0] == "--snapshot-details" || args[0] == "--snapshot-kernel-menu"))
        {
            using (Dashboard widget = new Dashboard()) widget.SaveSnapshot(args[1], args[0],
                args.Length == 3 ? args[2] : null);
            return;
        }

        bool first;
        using (Mutex instance = new Mutex(true, @"Local\InklingWidget.Dashboard", out first))
        {
            if (first) Application.Run(new Dashboard());
            else
            {
                IntPtr window = FindWindow(null, Title);
                if (window == IntPtr.Zero) return;
                ShowWindowAsync(window, 9);
                SetForegroundWindow(window);
            }
        }
    }
}

internal sealed class Dashboard : Form
{
    private static readonly Color Background = Color.FromArgb(19, 24, 29);
    private static readonly Color Surface = Color.FromArgb(29, 37, 44);
    private static readonly Color Line = Color.FromArgb(51, 63, 73);
    private static readonly Color TextColor = Color.FromArgb(242, 247, 249);
    private static readonly Color Muted = Color.FromArgb(166, 185, 197);
    private static readonly Color Mint = Color.FromArgb(126, 221, 185);
    private static readonly Color Amber = Color.FromArgb(255, 204, 126);
    private static readonly Color Generated = Color.FromArgb(132, 183, 238);
    private static readonly Color InputSignal = Color.FromArgb(255, 188, 77);
    private static readonly Color OutputSignal = Color.FromArgb(86, 208, 255);
    private static readonly Color CompactionSignal = Color.FromArgb(190, 160, 255);
    private static readonly Color IdleSignal = Color.FromArgb(122, 141, 155);
    private static readonly Color ErrorColor = Color.FromArgb(255, 159, 158);
    private static readonly CultureInfo NumberFormat = CultureInfo.InvariantCulture;
    private readonly Label contextHeader, sessionTitle, empty, runtimeName;
    private readonly RateArrow inputArrow, outputArrow;
    private readonly NumberLabel contextUsed, contextLimit, inputRate, outputRate, processId, vram, inputLimitDetail, outputLimitDetail;
    private readonly Label[] sessionRows = new Label[3];
    private readonly Label[] sessionTimes = new Label[3];
    private readonly List<Control> detailControls = new List<Control>();
    private readonly ToolTip hints = new ToolTip();
    private readonly ActionButton power;
    private readonly Meter meter;
    private readonly Button detailsToggle, logs, kernelButton;
    private readonly ContextMenuStrip kernelMenu = new ContextMenuStrip();
    private Dictionary<string, object> kernelView;
    private string kernelError;
    private readonly CheckBox pinned;
    private readonly ListBox modelList;
    private readonly Dictionary<Control, int> bodyPositions = new Dictionary<Control, int>();
    private ModelRow[] modelRows = new ModelRow[0];
    private Process backend;
    private bool applyingModelRows, renderingSnapshot, detailsOpen;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    internal Dashboard()
    {
        Text = Program.Title;
        Icon = SystemIcons.Application;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        ClientSize = new Size(390, 245);
        MaximizeBox = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Background;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 10f);
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Rectangle display = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(Math.Max(display.Left, display.Right - Width - 20), display.Top + 40);
        SuspendLayout();

        Label title = AddLabel(Program.Title, 20, 12, 205, 36, 18f, TextColor, true);
        title.MouseDown += DragWindow;
        MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Y < modelList.Top) DragWindow(sender, e); };
        AddChromeButton("Minimize", 306, false, delegate { WindowState = FormWindowState.Minimized; });
        AddChromeButton("Close widget", 342, true, delegate { Close(); });
        power = AddButton("Start", 265, 13, 34, 33, true);
        power.Glyph = 3;
        power.AccessibleDescription = "Controls Inkling 2 Mini";
        power.Click += delegate { SendCommand("power"); };
        hints.SetToolTip(power, "Start Inkling 2 Mini");
        pinned = new PinToggle { Text = "Always on top", AccessibleName = "Always on top", Checked = true,
            Bounds = new Rectangle(230, 16, 28, 27), BackColor = Background, Cursor = Cursors.Hand };
        pinned.CheckedChanged += delegate {
            TopMost = pinned.Checked;
            hints.SetToolTip(pinned, pinned.Checked ? "Turn off always on top" : "Keep widget on top");
        };
        hints.SetToolTip(pinned, "Turn off always on top");
        Controls.Add(pinned);
        modelList = new ListBox { Bounds = new Rectangle(20, 52, 350, 23), IntegralHeight = false,
            BorderStyle = BorderStyle.None, BackColor = Background, ForeColor = TextColor,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 23, AccessibleName = "Loaded models", Visible = false };
        modelList.DrawItem += DrawModel;
        modelList.SelectedIndexChanged += delegate {
            var item = modelList.SelectedItem as ModelRow;
            if (!applyingModelRows && item != null) SendCommand("select", item.Key);
        };
        Controls.Add(modelList);
        AddLine(55);

        contextHeader = AddLabel("Context", 20, 66, 350, 18, 9f, Muted, true);
        var context = AddLineOfText(20, 86, 350, 33);
        contextUsed = AddNumber(context, 17f, 0, 0, TextColor, reserveApproximation: true);
        AddInline(context, "/", 13f, 5, Muted);
        contextLimit = AddNumber(context, 13f, 5, 0, Muted);
        AddInline(context, "tokens", 9f, 10, Muted);
        meter = new Meter { Bounds = new Rectangle(20, 125, 350, 7), AccessibleName = "Context usage" };
        Controls.Add(meter);
        hints.SetToolTip(meter, "Used input · available input · output reserve");

        AddLabel("Input", 20, 147, 170, 18, 9f, Muted);
        AddLabel("Output", 202, 147, 168, 18, 9f, Muted);
        var input = AddLineOfText(20, 167, 170, 29);
        inputArrow = new RateArrow(false);
        input.Controls.Add(inputArrow);
        inputRate = AddNumber(input, 15f, 0, 0, TextColor);
        AddInline(input, "tok/s", 9f, 8, Muted);
        var output = AddLineOfText(202, 167, 168, 29);
        outputArrow = new RateArrow(true);
        output.Controls.Add(outputArrow);
        outputRate = AddNumber(output, 15f, 0, 1, TextColor, reserveApproximation: true);
        AddInline(output, "tok/s", 9f, 8, Muted);
        AddLine(204);

        detailsToggle = AddButton("Details", 12, 209, 122, 26, false, true);
        detailsToggle.TextAlign = ContentAlignment.MiddleLeft;
        detailsToggle.Padding = new Padding(8, 0, 8, 0);
        detailsToggle.Click += delegate { ToggleDetails(); };
        kernelButton = AddButton("Kernel  ▾", 194, 209, 176, 26, false, true);
        kernelButton.AccessibleName = "Kernel version";
        kernelMenu.Font = modelList.Font;
        kernelMenu.ShowImageMargin = false;
        kernelMenu.ShowCheckMargin = true;
        kernelButton.Click += delegate { OpenKernelMenu(); };
        detailControls.Add(kernelButton);
        int detailsTop = detailsToggle.Bottom + 15;
        var model = AddLineOfText(20, detailsTop, 350, 22);
        runtimeName = AddInline(model, "—", 9f, 0, Muted, 14);
        AddInline(model, "PID", 9f, 0, Muted);
        processId = AddNumber(model, 9f, 0, 0, TextColor, "0", 14);
        vram = AddNumber(model, 9f, 0, 1, TextColor);
        AddInline(model, "GiB VRAM", 9f, 0, Muted);
        detailControls.Add(model);
        var limits = AddLineOfText(20, detailsTop + 25, 176, 22);
        AddInline(limits, "Input limit", 9f, 0, Muted);
        inputLimitDetail = AddNumber(limits, 9f, 0, 0, TextColor);
        AddInline(limits, "tokens", 9f, 0, Muted);
        var reserve = AddLineOfText(202, detailsTop + 25, 168, 22);
        AddInline(reserve, "Reserve", 9f, 0, Muted).AccessibleName = "Output reserve";
        outputLimitDetail = AddNumber(reserve, 9f, 0, 0, TextColor);
        AddInline(reserve, "tokens", 9f, 0, Muted);
        detailControls.Add(limits);
        detailControls.Add(reserve);
        sessionTitle = AddLabel("Sessions", 20, detailsTop + 56, 245, 20, 10f, TextColor, true);
        empty = AddLabel("Use the model in Copilot or OpenCode to see sessions here.", 20, detailsTop + 80, 350, 21, 9f, Muted);
        logs = AddButton("Logs", 286, detailsTop + 54, 84, 23, false, true);
        logs.Click += delegate { Directory.CreateDirectory(Program.State); Process.Start("explorer.exe", Quote(Program.State)); };
        detailControls.AddRange(new Control[] { sessionTitle, logs });
        for (int i = 0; i < sessionRows.Length; i++)
        {
            int y = detailsTop + 80 + 20 * i;
            sessionRows[i] = AddLabel("", 20, y, 263, 20, 9f, Muted);
            sessionTimes[i] = AddLabel("", 291, y, 79, 20, 9f, Muted);
            sessionTimes[i].TextAlign = ContentAlignment.MiddleRight;
        }
        foreach (Control control in detailControls) control.Visible = false;
        UpdateSessions(new Dictionary<string, object>());
        foreach (Control control in Controls)
            if (control.Top >= 55) bodyPositions.Add(control, control.Top);
        ResumeLayout(false);

        Shown += delegate {
            foreach (Control control in bodyPositions.Keys.ToArray()) bodyPositions[control] = control.Top;
            if (renderingSnapshot) return;
            Location = new Point(Math.Max(display.Left, display.Right - Width - 20),
                                 Math.Max(display.Top, Math.Min(display.Top + 40, display.Bottom - Height)));
            ConnectBackend();
        };
        FormClosed += delegate { DisconnectBackend(); hints.Dispose(); kernelMenu.Dispose(); };
        power.TabIndex = 0;
        pinned.TabIndex = 1;
        modelList.TabIndex = 2;
        detailsToggle.TabIndex = 3;
        kernelButton.TabIndex = 4;
        logs.TabIndex = 5;
        ActiveControl = power;
    }

    private void DragWindow(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
    }

    private void ToggleDetails()
    {
        detailsOpen = !detailsOpen;
        detailsToggle.Text = detailsOpen ? "Hide details" : "Details";
        foreach (Control control in detailControls) control.Visible = detailsOpen;
        UpdateSessionVisibility();
        ResizeForContent();
        SendCommand("details", open: detailsOpen);
    }

    private void ResizeForContent()
    {
        ClientSize = new Size(ClientSize.Width, detailsOpen ? sessionRows.Last().Bottom + 13 : detailsToggle.Bottom + 10);
        Rectangle display = Screen.FromControl(this).WorkingArea;
        if (Bottom > display.Bottom) Top = Math.Max(display.Top, display.Bottom - Height);
    }

    private sealed class ModelRow
    {
        internal string Key, Label, Source;
        public override string ToString() { return Label; }
    }

    private void ApplyModelRows(object[] rows, string selected)
    {
        var found = (rows ?? new object[0]).OfType<Dictionary<string, object>>()
            .Select(row => new ModelRow { Key = Str(row, "key"), Label = Str(row, "label"), Source = Str(row, "source") }).ToArray();
        bool resized = Math.Min(3, found.Length) != Math.Min(3, modelRows.Length);
        bool changed = found.Length != modelRows.Length ||
            !found.Zip(modelRows, (a, b) => a.Key == b.Key && a.Label == b.Label && a.Source == b.Source).All(equal => equal);
        int index = Array.FindIndex(found, row => row.Key == selected);
        applyingModelRows = true;
        try
        {
            if (changed)
            {
                modelRows = found;
                modelList.BeginUpdate();
                modelList.Items.Clear();
                modelList.Items.AddRange(modelRows);
                modelList.EndUpdate();
            }
            if (modelList.SelectedIndex != index) modelList.SelectedIndex = index;
        }
        finally { applyingModelRows = false; }
        if (resized)
        {
            int offset = found.Length == 0 ? 0 : Math.Min(3, found.Length) * modelList.ItemHeight + 6;
            modelList.Height = Math.Min(3, found.Length) * modelList.ItemHeight;
            modelList.Visible = found.Length > 0;
            foreach (var item in bodyPositions) item.Key.Top = item.Value + offset;
            ResizeForContent();
        }
    }

    private void DrawModel(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= modelList.Items.Count) return;
        var model = (ModelRow)modelList.Items[e.Index];
        bool chosen = (e.State & DrawItemState.Selected) != 0;
        using (Brush fill = new SolidBrush(chosen ? Surface : Background)) e.Graphics.FillRectangle(fill, e.Bounds);
        var left = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 96, e.Bounds.Height);
        var right = new Rectangle(e.Bounds.Right - 84, e.Bounds.Y, 78, e.Bounds.Height);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(e.Graphics, model.Label, Font, left, chosen ? Mint : TextColor, flags);
        TextRenderer.DrawText(e.Graphics, model.Source, Font, right, Muted, flags | TextFormatFlags.Right);
        if (modelList.Focused && (e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (ClientSize.Width < 28 || ClientSize.Height < 28) return;
        Region previous = Region;
        using (GraphicsPath border = Rounded(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), 13))
            Region = new Region(border);
        if (previous != null) previous.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath border = Rounded(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), 12))
        using (Pen edge = new Pen(Line)) e.Graphics.DrawPath(edge, border);
    }

    private static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int diameter = radius * 2;
        GraphicsPath path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private Label AddLabel(string text, int x, int y, int width, int height, float size, Color color, bool strong = false)
    {
        Label label = new PaintedLabel { Text = text, Bounds = new Rectangle(x, y, width, height),
            AutoEllipsis = true, ForeColor = color, Font = new Font("Segoe UI", size, strong ? FontStyle.Bold : FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        Controls.Add(label);
        return label;
    }

    private FlowLayoutPanel AddLineOfText(int x, int y, int width, int height)
    {
        var panel = new FlowLayoutPanel { Bounds = new Rectangle(x, y, width, height),
            WrapContents = false, FlowDirection = FlowDirection.LeftToRight };
        Controls.Add(panel);
        return panel;
    }

    private static Label AddInline(Control parent, string text, float size, int top, Color color, int gap = 5)
    {
        var label = new PaintedLabel { Text = text, AutoSize = true, ForeColor = color,
            Font = new Font("Segoe UI", size), Margin = new Padding(0, top, gap, 0) };
        parent.Controls.Add(label);
        return label;
    }

    private static NumberLabel AddNumber(Control parent, float size, int top, int decimals, Color color,
        string format = null, int gap = 5, bool reserveApproximation = false)
    {
        var number = new NumberLabel(decimals, format) { Text = "—", AutoSize = true, ForeColor = color,
            Font = new Font("Segoe UI", size, FontStyle.Bold), Margin = new Padding(0, top, gap, 0),
            Padding = new Padding(reserveApproximation ? 15 : 0, 0, 0, 0) };
        parent.Controls.Add(number);
        return number;
    }

    private ActionButton AddButton(string text, int x, int y, int width, int height, bool primary, bool quiet = false)
    {
        ActionButton button = new ActionButton { Text = text, Bounds = new Rectangle(x, y, width, height),
            Primary = primary, Quiet = quiet, BackColor = Background,
            Font = new Font("Segoe UI", quiet ? 8.5f : 10f, FontStyle.Bold), Cursor = Cursors.Hand };
        Controls.Add(button);
        return button;
    }

    private void AddChromeButton(string accessibleName, int x, bool close, Action action)
    {
        ActionButton button = new ActionButton { AccessibleName = accessibleName, Bounds = new Rectangle(x, 17, 28, 26),
            Glyph = close ? 2 : 1, Quiet = true, BackColor = Background, Cursor = Cursors.Hand, TabIndex = close ? 6 : 5 };
        button.Click += delegate { action(); };
        Controls.Add(button);
        hints.SetToolTip(button, accessibleName);
    }

    private void AddLine(int y)
    {
        Control divider = new Panel { Bounds = new Rectangle(20, y, 350, 1), BackColor = Line };
        Controls.Add(divider);
    }

    private static readonly TextFormatFlags Centered = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

    private class PaintedLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var text = new Rectangle(Padding.Left, Padding.Top, Math.Max(0, Width - Padding.Horizontal),
                Math.Max(0, Height - Padding.Vertical));
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            if (TextAlign == ContentAlignment.MiddleRight) flags |= TextFormatFlags.Right;
            TextRenderer.DrawText(e.Graphics, Text, Font, text, ForeColor, flags);
        }
    }

    private enum FlowMark { Idle, Queued, Prefill, Active, Compacting }

    private sealed class RateArrow : Control
    {
        private readonly bool outgoing;
        private FlowMark mark;

        internal RateArrow(bool outgoing)
        {
            this.outgoing = outgoing;
            Size = new Size(16, 20);
            Margin = new Padding(0, 4, 4, 0);
            AccessibleName = outgoing ? "Output flow" : "Input flow";
        }

        internal void SetMark(FlowMark value)
        {
            if (mark == value) return;
            mark = value;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            float scale = e.Graphics.DpiX / 96f;
            float x = Width / 2f, y = Height / 2f;
            float direction = outgoing ? -scale : scale;
            bool highlighted = mark != FlowMark.Idle;
            Color signal = mark == FlowMark.Compacting ? CompactionSignal : outgoing ? OutputSignal : InputSignal;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (highlighted)
            {
                int side = (int)Math.Round(15 * scale);
                var bounds = new Rectangle((Width - side) / 2, (Height - side) / 2, side, side);
                using (GraphicsPath shape = Rounded(bounds, (int)Math.Round(4 * scale)))
                {
                    if (mark == FlowMark.Queued)
                    {
                        using (var outline = new Pen(signal, scale)) e.Graphics.DrawPath(outline, shape);
                    }
                    else
                    {
                        using (var fill = new SolidBrush(signal)) e.Graphics.FillPath(fill, shape);
                    }
                }
            }
            Color ink = mark == FlowMark.Queued ? signal : highlighted ? Background : IdleSignal;
            using (Pen arrow = new Pen(ink, 1.5f * scale))
            {
                arrow.LineJoin = LineJoin.Round;
                if (mark == FlowMark.Compacting)
                {
                    Chevron(e.Graphics, arrow, x, y - scale, scale, scale);
                    Chevron(e.Graphics, arrow, x, y + scale, scale, -scale);
                }
                else if (mark == FlowMark.Prefill)
                {
                    Chevron(e.Graphics, arrow, x, y, scale, scale);
                    Chevron(e.Graphics, arrow, x, y + 4 * scale, scale, scale);
                }
                else
                {
                    float tip = y + 4.5f * direction;
                    e.Graphics.DrawLine(arrow, x, y - 4.5f * direction, x, tip);
                    Chevron(e.Graphics, arrow, x, tip, scale, direction);
                }
            }
        }

        private static void Chevron(Graphics g, Pen pen, float x, float tip, float scale, float direction)
        {
            g.DrawLines(pen, new[] { new PointF(x - 3 * scale, tip - 3 * direction),
                new PointF(x, tip), new PointF(x + 3 * scale, tip - 3 * direction) });
        }
    }

    private sealed class NumberLabel : PaintedLabel
    {
        private readonly int decimals;
        private readonly string format;
        private double? current;
        private bool approximate;

        internal NumberLabel(int decimals, string format)
        {
            this.decimals = decimals;
            this.format = format ?? (decimals == 0 ? "N0" : "N1");
        }

        internal void SetValue(double? value, bool estimate = false)
        {
            if (value.HasValue) value = Math.Round(value.Value, decimals);
            estimate = estimate && value.HasValue;
            if (current != value)
            {
                current = value;
                Text = Format(value, format);
            }
            if (approximate != estimate)
            {
                approximate = estimate;
                AccessibleDescription = estimate ? "Estimated value" : null;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (approximate && Padding.Left > 0)
                TextRenderer.DrawText(e.Graphics, "≈", Font, new Rectangle(0, 0, Padding.Left, Height), Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    private sealed class ActionButton : Button
    {
        internal bool Primary, Quiet;
        internal int Glyph;
        private bool hover, down;
        private Color signal;

        internal ActionButton()
        {
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        internal void SetSignal(Color value)
        {
            if (signal == value) return;
            signal = value;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnMouseCaptureChanged(EventArgs e) { if (!Capture) down = false; Invalidate(); base.OnMouseCaptureChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = Quiet && !hover && !Focused ? Background : Surface;
            if (Enabled && Primary) fill = down ? Color.FromArgb(102, 191, 156) : hover ? Color.FromArgb(156, 235, 207) : Mint;
            else if (Enabled && hover) fill = Glyph == 2 ? Color.FromArgb(105, 49, 54) : down ? Line : Surface;
            if (!signal.IsEmpty) fill = down ? Line : Surface;
            using (GraphicsPath shape = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 5))
            using (Brush paint = new SolidBrush(fill))
            {
                e.Graphics.FillPath(paint, shape);
                if ((!Primary && !Quiet) || Focused && ShowFocusCues)
                    using (Pen border = new Pen(Focused && ShowFocusCues ? Mint : Line)) e.Graphics.DrawPath(border, shape);
            }
            Color ink = !signal.IsEmpty ? signal : !Enabled ? Muted : Primary ? Background : Quiet && Glyph == 0 ? Mint : TextColor;
            if (Glyph == 0)
            {
                var text = new Rectangle(Padding.Left, Padding.Top, Width - Padding.Horizontal, Height - Padding.Vertical);
                var flags = TextAlign == ContentAlignment.MiddleLeft
                    ? TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding
                    : Centered;
                TextRenderer.DrawText(e.Graphics, Text, Font, text, ink, flags);
            }
            else if (Glyph == 3)
            {
                float x = Width / 2f - 5.5f, y = Height / 2f;
                using (Pen pen = new Pen(ink, 1.4f))
                {
                    e.Graphics.DrawArc(pen, x, y - 5, 11, 11, -44, 268);
                    e.Graphics.DrawLine(pen, x + 5.5f, y - 7, x + 5.5f, y - 1);
                }
            }
            else
            {
                int x = Width / 2, y = Height / 2;
                using (Pen pen = new Pen(ink, 1.3f))
                {
                    if (Glyph == 1) e.Graphics.DrawLine(pen, x - 4, y + 2, x + 4, y + 2);
                    else
                    {
                        e.Graphics.DrawLine(pen, x - 4, y - 4, x + 4, y + 4);
                        e.Graphics.DrawLine(pen, x + 4, y - 4, x - 4, y + 4);
                    }
                }
            }
        }
    }

    private sealed class PinToggle : CheckBox
    {
        private bool hover;

        internal PinToggle()
        {
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (hover)
                using (GraphicsPath shape = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 5))
                using (Brush fill = new SolidBrush(Surface)) e.Graphics.FillPath(fill, shape);
            int x = Width / 2, y = Height / 2;
            using (Pen outline = new Pen(Checked ? Mint : Muted, 1.25f))
            {
                e.Graphics.DrawPolygon(outline, new[] { new Point(x - 4, y - 7), new Point(x + 4, y - 7),
                    new Point(x + 3, y - 2), new Point(x + 5, y + 1), new Point(x - 5, y + 1), new Point(x - 3, y - 2) });
                e.Graphics.DrawLine(outline, x, y + 1, x, y + 7);
            }
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle, Muted, Background);
        }
    }

    private sealed class Meter : Control
    {
        private double used, boundary, output;
        private double? loaded;
        private bool alert, loading;

        internal void UpdateBudget(double nextUsed, double nextBoundary, double nextOutput, bool nextAlert,
            bool nextLoading, double? nextLoaded)
        {
            if (nextUsed == used && nextBoundary == boundary && nextOutput == output &&
                nextAlert == alert && nextLoading == loading && nextLoaded == loaded) return;
            used = nextUsed;
            boundary = nextBoundary;
            output = nextOutput;
            alert = nextAlert;
            loading = nextLoading;
            loaded = nextLoaded;
            string description = !loading ? "Used input, available input and output reserve" :
                loaded.HasValue && used > 0 ? "Context loaded " + (loaded.Value / used).ToString("P0", NumberFormat) :
                "Loading context";
            if (AccessibleDescription != description) AccessibleDescription = description;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Line);
            int split = (int)Math.Round(Width * boundary);
            if (split > 0 && split < Width)
                using (Brush reserve = new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(107, 128, 148), Surface))
                    e.Graphics.FillRectangle(reserve, split, 0, Width - split, Height);
            int input = (int)Math.Round(Width * used);
            if (loading)
            {
                using (Brush target = loaded.HasValue ? (Brush)new SolidBrush(Color.FromArgb(87, 65, 36)) :
                    new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(122, 95, 55), Surface))
                    e.Graphics.FillRectangle(target, 0, 0, input, Height);
                if (loaded.HasValue)
                    using (Brush fill = new SolidBrush(InputSignal))
                        e.Graphics.FillRectangle(fill, 0, 0, (int)Math.Round(Width * loaded.Value), Height);
            }
            else
                using (Brush fill = new SolidBrush(alert ? Amber : Mint))
                    e.Graphics.FillRectangle(fill, 0, 0, input, Height);
            using (Brush generated = new SolidBrush(Generated))
                e.Graphics.FillRectangle(generated, split, 0, (int)Math.Round(Width * output), Height);
        }
    }

    private static string Quote(string value) { return "\"" + value + "\""; }

    private static ProcessStartInfo BackendStart(string args)
    {
        var start = new ProcessStartInfo(Application.ExecutablePath, "--backend " + args) {
                WorkingDirectory = Program.Root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.EnvironmentVariables["INKLING_WIDGET_STATE"] = Program.State;
        return start;
    }

    private void ConnectBackend()
    {
        power.Enabled = false;
        try
        {
            backend = Process.Start(BackendStart(""));
            backend.StandardInput.AutoFlush = true;
            backend.OutputDataReceived += delegate(object sender, DataReceivedEventArgs eventArgs) {
                if (!String.IsNullOrEmpty(eventArgs.Data)) OnViewReceived(eventArgs.Data);
            };
            backend.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs eventArgs) {
                if (eventArgs.Data != null) Debug.WriteLine(eventArgs.Data);
            };
            backend.Exited += delegate {
                if (IsHandleCreated && !IsDisposed)
                    try { BeginInvoke((MethodInvoker)ShowBackendError); } catch (InvalidOperationException) { }
            };
            backend.EnableRaisingEvents = true;
            backend.BeginOutputReadLine();
            backend.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ShowBackendError();
        }
    }

    private void DisconnectBackend()
    {
        if (backend == null) return;
        try { backend.StandardInput.Close(); }
        catch (IOException) { }
        backend.Dispose();
        backend = null;
    }

    private void SendCommand(string action, string key = null, bool? open = null, string file = null)
    {
        if (backend == null) return;
        var message = new Dictionary<string, object> { { "action", action } };
        if (key != null) message["key"] = key;
        if (file != null) message["file"] = file;
        if (open.HasValue) message["open"] = open.Value;
        try { backend.StandardInput.WriteLine(new JavaScriptSerializer().Serialize(message)); }
        catch (IOException) { ShowBackendError(); }
        catch (InvalidOperationException) { ShowBackendError(); }
    }

    private void ShowBackendError()
    {
        if (IsDisposed) return;
        ShowActivity("error", null, false, "Backend disconnected");
        hints.SetToolTip(power, "Backend disconnected");
        power.Enabled = false;
        kernelButton.Enabled = false;
    }

    private string PickKernelFile(bool catalog)
    {
        using (var picker = new OpenFileDialog {
            Title = catalog ? "Import kernel versions" : "Locate the verified kernel module",
            Filter = catalog ? "Workbench catalog|kernel-versions.json|JSON files|*.json" : "GPU kernel module|*.hsaco",
            RestoreDirectory = true })
            return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private void OpenKernelMenu()
    {
        if (SystemInformation.HighContrast)
            kernelMenu.RenderMode = ToolStripRenderMode.System;
        else if (!(kernelMenu.Renderer is KernelMenuRenderer))
            kernelMenu.Renderer = new KernelMenuRenderer();
        kernelMenu.MinimumSize = new Size(kernelButton.Width, 0);
        while (kernelMenu.Items.Count != 0) kernelMenu.Items[0].Dispose();
        var rows = Get(kernelView, "versions") as object[] ?? new object[0];
        if (!String.IsNullOrEmpty(kernelError))
            kernelMenu.Items.Add(kernelError).Enabled = false;
        foreach (var row in rows.OfType<Dictionary<string, object>>())
        {
            string key = Str(row, "key");
            bool available = Flag(row, "available");
            string label = key + (key == Str(kernelView, "active") ? "  (running)" : "") + (available ? "" : "…");
            var item = new ToolStripMenuItem(label) { Checked = key == Str(kernelView, "selected"), AccessibleName = key };
            item.Click += delegate {
                string file = available ? null : PickKernelFile(false);
                if (available || file != null) SendCommand("kernel_select", key, file: file);
            };
            kernelMenu.Items.Add(item);
        }
        if (rows.Length > 0) kernelMenu.Items.Add(new ToolStripSeparator());
        if (Flag(kernelView, "override"))
            kernelMenu.Items.Add("Use engine default", null, delegate { SendCommand("kernel_select", ""); });
        kernelMenu.Items.Add("Import versions…", null, delegate {
            string file = PickKernelFile(true);
            if (file != null) SendCommand("kernel_import", file: file);
        });
        kernelMenu.Show(kernelButton, new Point(0, kernelButton.Height));
    }

    private sealed class KernelMenuRenderer : ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(Surface);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(Line))
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            int inset = Math.Max(2, e.Item.Height / 8);
            var bounds = new Rectangle(inset, 1, e.Item.Width - 2 * inset, e.Item.Height - 2);
            using (var path = Rounded(bounds, inset + 1))
            using (var fill = new SolidBrush(Line))
                e.Graphics.FillPath(fill, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? TextColor : Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var box = e.ImageRectangle;
            float x = box.X + box.Width * .5f, y = box.Y + box.Height * .5f;
            float size = Math.Min(box.Width, box.Height) * .32f;
            var saved = e.Graphics.Save();
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Mint, Math.Max(1.6f, size / 3f)) {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                e.Graphics.DrawLines(pen, new[] {
                    new PointF(x - size, y), new PointF(x - size / 3, y + size * .6f),
                    new PointF(x + size, y - size * .7f) });
            e.Graphics.Restore(saved);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int inset = Math.Max(6, e.Item.Font.Height / 2);
            using (var pen = new Pen(Line))
                e.Graphics.DrawLine(pen, inset, e.Item.Height / 2, e.Item.Width - inset, e.Item.Height / 2);
        }
    }

    private static Dictionary<string, object> ParseView(string wire)
    {
        return new JavaScriptSerializer().DeserializeObject(wire) as Dictionary<string, object>;
    }

    private void OnViewReceived(string wire)
    {
        try
        {
            var view = ParseView(wire);
            if (view == null || IsDisposed || !IsHandleCreated) return;
            BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) ApplyView(view); });
        }
        catch (InvalidOperationException) { }
        catch (ArgumentException ex) { Debug.WriteLine(ex); }
    }

    private void ApplyView(Dictionary<string, object> view)
    {
        if (view.ContainsKey("kernel") || view.ContainsKey("kernel_error"))
        {
            if (view.ContainsKey("kernel")) kernelView = Get(view, "kernel") as Dictionary<string, object>;
            if (view.ContainsKey("kernel_error")) kernelError = Get(view, "kernel_error") as string;
            string label = kernelError != null ? "Kernel  ⚠" : Str(kernelView, "label", "Kernel  ▾");
            string hint = kernelError ?? Str(kernelView, "hint", "Choose the GPU kernel for the next start");
            SetText(kernelButton, label);
            if (kernelButton.AccessibleDescription != hint)
            {
                kernelButton.AccessibleDescription = hint;
                hints.SetToolTip(kernelButton, hint);
            }
        }
        if (view.ContainsKey("models")) ApplyModelRows(Get(view, "models") as object[], Str(view, "selected"));
        if (view.ContainsKey("activity")) ShowActivity(Str(view, "tone"), Str(view, "input_phase"),
            Flag(view, "output_active"), Str(view, "input_hint", "Input idle"));

        var action = Get(view, "power") as Dictionary<string, object>;
        if (action != null)
        {
            bool accent = Flag(action, "accent");
            if (power.Primary != accent) { power.Primary = accent; power.Invalidate(); }
            power.Enabled = Flag(action, "enabled");
            SetText(power, Str(action, "label"));
            string hint = Str(action, "hint");
            if (hints.GetToolTip(power) != hint) hints.SetToolTip(power, hint);
        }

        var context = Get(view, "context") as Dictionary<string, object>;
        if (context != null)
        {
            SetText(contextHeader, Str(context, "heading", "Context"));
            contextUsed.SetValue(Num(context, "used"), Flag(context, "approximate"));
            contextLimit.SetValue(Num(context, "total"));
            meter.UpdateBudget(Num(context, "bar_used").GetValueOrDefault(),
                Num(context, "bar_boundary").GetValueOrDefault(),
                Num(context, "bar_generated").GetValueOrDefault(), Flag(context, "bar_alert"),
                Flag(context, "bar_loading"), Num(context, "bar_loaded"));
            inputLimitDetail.SetValue(Num(context, "input_limit"));
            outputLimitDetail.SetValue(Num(context, "output_limit"));
        }
        var rates = Get(view, "rates") as Dictionary<string, object>;
        if (rates != null)
        {
            inputRate.SetValue(Num(rates, "input"));
            outputRate.SetValue(Num(rates, "output"), Flag(rates, "approximate"));
        }

        var detail = Get(view, "details") as Dictionary<string, object>;
        if (detail != null)
        {
            SetText(runtimeName, Str(detail, "runtime", "—"));
            processId.SetValue(Num(detail, "pid"));
            vram.SetValue(Num(detail, "vram"));
            UpdateSessions(detail);
        }
    }

    private void ShowActivity(string tone, string inputPhase, bool outgoing, string inputHint)
    {
        FlowMark inputMark;
        switch (inputPhase)
        {
            case "queued": inputMark = FlowMark.Queued; break;
            case "prefill": inputMark = FlowMark.Prefill; break;
            case "compacting": inputMark = FlowMark.Compacting; break;
            default: inputMark = FlowMark.Idle; break;
        }
        SetArrow(inputArrow, inputMark, inputHint);
        SetArrow(outputArrow, outgoing ? FlowMark.Active : FlowMark.Idle, outgoing ? "Generating" : "Output idle");
        power.SetSignal(tone == "pending" ? Amber : tone == "error" ? ErrorColor : Color.Empty);
    }

    private void SetArrow(RateArrow arrow, FlowMark mark, string hint)
    {
        arrow.SetMark(mark);
        if (hints.GetToolTip(arrow) == hint) return;
        hints.SetToolTip(arrow, hint);
        arrow.AccessibleDescription = hint;
    }

    private void UpdateSessions(Dictionary<string, object> details)
    {
        var rows = Get(details, "sessions") as object[];
        int count = rows == null ? 0 : rows.Length;
        SetText(sessionTitle, Str(details, "sessions_title", "Sessions"));
        SetText(empty, Str(details, "empty", "Use the model in Copilot or OpenCode to see sessions here."));
        for (int i = 0; i < sessionRows.Length; i++)
        {
            var value = i < count ? rows[i] : null;
            var row = value as Dictionary<string, object>;
            SetText(sessionRows[i], Str(row, "label", value as string ?? ""));
            SetText(sessionTimes[i], Str(row, "time"));
            string hint = Str(row, "hint");
            if (hints.GetToolTip(sessionTimes[i]) != hint)
            {
                hints.SetToolTip(sessionTimes[i], hint);
                sessionTimes[i].AccessibleDescription = hint;
            }
        }
        UpdateSessionVisibility();
    }

    private void UpdateSessionVisibility()
    {
        empty.Visible = detailsOpen && sessionRows[0].Text.Length == 0;
        for (int i = 0; i < sessionRows.Length; i++)
        {
            bool visible = detailsOpen && sessionRows[i].Text.Length > 0;
            sessionRows[i].Visible = visible;
            sessionTimes[i].Visible = visible && sessionTimes[i].Text.Length > 0;
        }
    }

    private static void SetText(Control control, string text)
    {
        if (control.Text != text) control.Text = text;
    }

    private static object Get(Dictionary<string, object> row, string key)
    {
        object value;
        return row != null && row.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object>[] Rows(Dictionary<string, object> data, string key)
    {
        return Get(data, key) as Dictionary<string, object>[] ?? EmptyRows;
    }
    private static readonly Dictionary<string, object>[] EmptyRows = new Dictionary<string, object>[0];

    private static string Str(Dictionary<string, object> row, string key, string fallback = "") { return Get(row, key) as string ?? fallback; }
    private static double? Num(Dictionary<string, object> row, string key)
    {
        object value = Get(row, key);
        return value == null ? (double?)null : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }
    private static bool Flag(Dictionary<string, object> row, string key) { return Get(row, key) is bool && (bool)Get(row, key); }
    private static string Format(double? value, string format = "N0") { return value.HasValue ? value.Value.ToString(format, NumberFormat) : "—"; }

    internal void SaveSnapshot(string path, string mode, string fixture)
    {
        renderingSnapshot = true;
        ShowInTaskbar = false;
        Location = new Point(SystemInformation.VirtualScreen.Right + 20, SystemInformation.VirtualScreen.Top);
        Show();
        if (mode != "--snapshot") ToggleDetails();
        if (fixture != null)
            ApplyView(ParseView(File.ReadAllText(fixture)));
        else using (var snapshot = Process.Start(BackendStart("--once")))
        {
            snapshot.StandardInput.Close();
            var view = ParseView(snapshot.StandardOutput.ReadToEnd());
            snapshot.WaitForExit();
            if (view == null || snapshot.ExitCode != 0) throw new InvalidOperationException("Could not read the backend view.");
            ApplyView(view);
        }
        Application.DoEvents();
        Control target = this;
        if (mode == "--snapshot-kernel-menu")
        {
            OpenKernelMenu();
            kernelMenu.Items[0].Select();
            Application.DoEvents();
            target = kernelMenu;
        }
        using (Bitmap bitmap = new Bitmap(target.Width, target.Height))
        {
            target.DrawToBitmap(bitmap, new Rectangle(Point.Empty, target.Size));
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        if (target == kernelMenu) kernelMenu.Close();
    }
}
