using System.Drawing;
using System.Windows.Forms;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// Notification-area icon with a quick-switch menu: Windows power mode, thermal profile, fans and the link.
/// Menu contents are read when it opens, so they always reflect the firmware and Windows.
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
    IReadOnlyList<SettingOption> _thermalOptions = [];
    string? _thermal;

    public TrayIcon(QuickActions actions, Action open, Action quick, Action exit, bool dark)
    {
        _actions = actions;
        _open = open;
        _quick = quick;
        _exit = exit;
        _menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors(dark));
        _ink = dark ? Color.FromArgb(0xEE, 0xF1, 0xF5) : Color.FromArgb(0x19, 0x20, 0x29);
        _menu.Opening += (_, _) => Build();
        _icon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "XPS Manager",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) _quick(); };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) _open(); };
        _tooltip.Tick += (_, _) => UpdateTooltip();
        _tooltip.Start();
        Build();
        _ = Task.Run(WarmUp);
    }

    /// <summary>The first BIOS read enumerates attributes (~2 s); do it before the menu is first opened.</summary>
    void WarmUp()
    {
        try
        {
            var state = _actions.Settings.Read();
            _thermalOptions = state.AvailableThermalModes;
            _thermal = state.ThermalMode;
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException) { }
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
        _menu.Items.Clear();
        var open = new ToolStripMenuItem("Open XPS Manager", null, (_, _) => _open()) { Font = new Font(_menu.Font, System.Drawing.FontStyle.Bold) };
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

        try
        {
            var state = _actions.Settings.Read();
            _thermalOptions = state.AvailableThermalModes;
            _thermal = state.ThermalMode;
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException) { }
        if (_thermalOptions.Count > 0)
        {
            var thermal = new ToolStripMenuItem("Thermal profile");
            foreach (var option in _thermalOptions)
            {
                var value = option.Value;
                thermal.DropDownItems.Add(new ToolStripMenuItem(option.Label, null, (_, _) => Run(() => _actions.SetThermal(value)))
                { Checked = string.Equals(value, _thermal, StringComparison.OrdinalIgnoreCase) });
            }
            _menu.Items.Add(thermal);
        }

        if (_actions.Policy.FanControlAvailable)
        {
            var current = config.FanFor(windowsMode);
            var fans = new ToolStripMenuItem(config.LinkWindowsPowerMode && windowsMode is not null
                ? $"Fans in {WindowsPowerModeClient.Label(windowsMode)}" : "Fans");
            fans.DropDownItems.Add(new ToolStripMenuItem("BIOS auto", null, (_, _) => Run(() => _actions.SetFan(FanSetting.Auto)))
            { Checked = current.Kind == FanSettingKind.Auto });
            foreach (var curve in config.Curves)
            {
                var name = curve.Name;
                fans.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => Run(() => _actions.SetFan(FanSetting.ForCurve(name))))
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

    void Run(Func<string> action)
    {
        try
        {
            action();
            UpdateTooltip();
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException or IOException
            or System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            ShowNotice("XPS Manager", e.Message, ToolTipIcon.Warning);
        }
    }

    public void Dispose()
    {
        _tooltip.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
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
