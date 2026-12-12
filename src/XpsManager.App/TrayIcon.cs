using System.Drawing;
using System.Windows.Forms;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// Notification-area icon with a quick-switch menu: Windows power mode, thermal profile, fans and the link.
/// The menu opens from the shared snapshot. All firmware work runs on the desktop hardware queue.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    readonly NotifyIcon _icon;
    readonly ContextMenuStrip _menu = new();
    readonly QuickActions _actions;
    readonly Action _open;
    readonly Action _quick;
    readonly Action _exit;
    readonly System.Windows.Threading.DispatcherTimer _tooltip = new() { Interval = TimeSpan.FromSeconds(10) };
    readonly Color _ink;
    bool _disposed;
    bool _busy;
    readonly Font _openFont;

    public TrayIcon(QuickActions actions, Action open, Action quick, Action exit, bool dark)
        : this(actions, open, quick, exit, dark, registerIcon: true) { }

    internal TrayIcon(QuickActions actions, Action open, Action quick, Action exit, bool dark, bool registerIcon)
    {
        _actions = actions;
        _open = open;
        _quick = quick;
        _exit = exit;
        _menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors(dark));
        _ink = dark ? Color.FromArgb(0xEE, 0xF1, 0xF5) : Color.FromArgb(0x19, 0x20, 0x29);
        _openFont = new Font(_menu.Font, System.Drawing.FontStyle.Bold);
        OpenTiming? menuTiming = null;
        _menu.Opening += (_, _) =>
        {
            menuTiming = OpenTiming.Start("menu");
            PrepareMenu();
            menuTiming?.Mark("controls-ready");
        };
        _menu.Paint += (_, _) => { menuTiming?.Mark("paint"); menuTiming = null; };
        _icon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "XPS Manager",
            ContextMenuStrip = _menu,
            Visible = registerIcon,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) _quick(); };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) _open(); };
        _tooltip.Tick += (_, _) => UpdateTooltip();
        if (registerIcon)
        {
            _tooltip.Start();
            PrepareMenu();
        }
    }

    // Also used by the isolated menu check, which never registers an icon or shows a menu.
    internal int PrepareMenu()
    {
        Build();
        App.RunGuarded(RefreshMenuAsync);
        return _menu.Items.Count;
    }

    internal bool ThermalEnabled => _menu.Items["thermal"]?.Enabled == true;

    async Task RefreshMenuAsync()
    {
        var item = _menu.Items["thermal"] as ToolStripMenuItem;
        try
        {
            var sample = await _actions.Hardware.RefreshAsync();
            // A previous opening or a read invalidated by resume must not change a newer menu.
            if (_disposed || item is null || item.IsDisposed || !_menu.Visible ||
                !ReferenceEquals(_actions.Hardware.Last, sample)) return;
            UpdateThermal(item, sample.Power);
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            if (!_disposed && item is { IsDisposed: false }) item.Enabled = false;
        }
    }

    public void ShowNotice(string title, string text, ToolTipIcon icon = ToolTipIcon.Info) =>
        _icon.ShowBalloonTip(5000, title, text, icon);

    void UpdateTooltip()
    {
        var status = _actions.Policy.Status;
        var parts = new List<string> { "XPS Manager" };
        if (_actions.Windows.Read() is { } mode) parts.Add(WindowsPowerModeClient.Label(mode));
        if (status?.Thermal is { } thermal) parts.Add(PowerSettings.ThermalModeLabel(thermal));
        if (status?.CpuTempC is { } temp && status.FanState is FanControlState.Curve or FanControlState.Fixed or FanControlState.Critical) parts.Add($"EC CPU {temp} °C");
        var text = string.Join(" · ", parts);
        _icon.Text = text.Length > 120 ? text[..120] : text;
    }

    void Build()
    {
        foreach (var item in _menu.Items.Cast<ToolStripItem>().ToArray())
        {
            _menu.Items.Remove(item);
            item.Dispose();
        }
        var open = new ToolStripMenuItem("Open XPS Manager", null, (_, _) => _open()) { Font = _openFont };
        _menu.Items.Add(open);
        _menu.Items.Add(new ToolStripSeparator());

        var config = _actions.Policy.SafeRead();
        var windowsMode = _actions.Windows.Read();

        var windows = new ToolStripMenuItem("Windows power mode");
        foreach (var mode in new[] { WindowsPowerMode.BestPowerEfficiency, WindowsPowerMode.Balanced, WindowsPowerMode.BestPerformance })
        {
            var m = mode;
            windows.DropDownItems.Add(new ToolStripMenuItem(WindowsPowerModeClient.Label(m), null, (_, _) => Run(() => _actions.SetWindowsMode(m)))
            { Checked = windowsMode == m });
        }
        if (windowsMode == WindowsPowerMode.EnergySaver)
            windows.DropDownItems.Add(new ToolStripMenuItem("Energy saver is on") { Enabled = false, Checked = true });
        _menu.Items.Add(windows);

        var thermal = new ToolStripMenuItem("Thermal profile") { Name = "thermal", Enabled = false };
        _menu.Items.Add(thermal);
        if (_actions.Hardware.Last is { Fresh: true } sample) UpdateThermal(thermal, sample.Power);

        if (_actions.Policy.FanControlAvailable)
        {
            var current = config.FanFor(windowsMode);
            var fans = new ToolStripMenuItem(config.LinkWindowsPowerMode && windowsMode is not null
                ? $"Fans in {WindowsPowerModeClient.Label(windowsMode)}" : "Fans");
            fans.DropDownItems.Add(new ToolStripMenuItem("BIOS auto", null, (_, _) => Run(() => _actions.SetFan(FanSetting.Auto).Label))
            { Checked = current.Kind == FanSettingKind.Auto });
            foreach (var curve in config.Curves)
            {
                var name = curve.Name;
                fans.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => Run(() => _actions.SetFan(FanSetting.ForCurve(name)).Label))
                { Checked = current.Kind == FanSettingKind.Curve && current.Curve == name });
            }
            if (current.Kind == FanSettingKind.Fixed)
                fans.DropDownItems.Add(new ToolStripMenuItem(current.Label) { Checked = true, Enabled = false });
            _menu.Items.Add(fans);
        }

        _menu.Items.Add(new ToolStripMenuItem("Follow Windows power mode", null, (_, _) => Run(() => _actions.SetLink(!config.LinkWindowsPowerMode)))
        { Checked = config.LinkWindowsPowerMode });

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => _exit()));
        Paint(_menu.Items);
    }

    void UpdateThermal(ToolStripMenuItem item, XpsManager.Core.PowerState state)
    {
        item.Enabled = !_busy && !_actions.Hardware.IsWriting && state.HasThermal && !state.AdminPasswordSet;
        if (item.DropDownItems.Count == 0)
        {
            foreach (var option in state.AvailableThermalModes)
                item.DropDownItems.Add(new ToolStripMenuItem(option.Label, null, (_, _) => Run(() => _actions.SetThermal(option.Value))) { Tag = option.Value });
            item.DropDown.Renderer = _menu.Renderer;
            Paint(item.DropDownItems);
        }
        foreach (var option in item.DropDownItems.OfType<ToolStripMenuItem>())
            option.Checked = string.Equals(option.Tag as string, state.ThermalMode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sub-menus don't inherit the renderer or text colour, so apply both to every level.</summary>
    void Paint(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            item.ForeColor = _ink;
            if (item is ToolStripMenuItem { HasDropDownItems: true } parent)
            {
                parent.DropDown.Renderer = _menu.Renderer;
                Paint(parent.DropDownItems);
            }
        }
    }

    void Run(Func<string> action) => App.RunGuarded(() => RunAsync(action));

    async Task RunAsync(Func<string> action)
    {
        if (_busy || _disposed) return;
        _busy = true;
        try
        {
            await _actions.Hardware.ExecuteAsync(action);
            if (_disposed) return;
            UpdateTooltip();
            await RefreshMenuAsync();
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException or IOException or InvalidDataException
            or System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            if (!_disposed) ShowNotice("XPS Manager", e.Message, ToolTipIcon.Warning);
        }
        finally { _busy = false; }
    }

    public void Dispose()
    {
        _disposed = true;
        _tooltip.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _openFont.Dispose();
    }

    sealed class MenuColors(bool dark) : ProfessionalColorTable
    {
        readonly Color _back = dark ? Color.FromArgb(0x1A, 0x20, 0x28) : Color.FromArgb(0xF8, 0xFA, 0xFD);
        readonly Color _hover = dark ? Color.FromArgb(0x23, 0x2A, 0x33) : Color.FromArgb(0xEF, 0xF2, 0xF6);
        readonly Color _rule = dark ? Color.FromArgb(0x3C, 0x44, 0x4F) : Color.FromArgb(0xDA, 0xDE, 0xE3);
        public override Color ToolStripDropDownBackground => _back;
        public override Color ImageMarginGradientBegin => _back;
        public override Color ImageMarginGradientMiddle => _back;
        public override Color ImageMarginGradientEnd => _back;
        public override Color MenuBorder => _rule;
        public override Color MenuItemBorder => _hover;
        public override Color MenuItemSelected => _hover;
        public override Color MenuItemSelectedGradientBegin => _hover;
        public override Color MenuItemSelectedGradientEnd => _hover;
        public override Color SeparatorDark => _rule;
        public override Color SeparatorLight => _back;
        public override Color CheckBackground => _hover;
        public override Color CheckSelectedBackground => _hover;
        public override Color CheckPressedBackground => _hover;
    }
}
