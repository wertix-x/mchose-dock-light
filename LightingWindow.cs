using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows.Forms;
using MagDock = Dock;

internal sealed class LightingWindow : Form
{
    private readonly Button colorButton = new Button { AutoSize = true, Text = "Выбрать цвет…" };
    private readonly Panel swatch = new Panel { Width = 42, Height = 27, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label hex = new Label { AutoSize = true, Margin = new Padding(6, 8, 0, 0) };
    private readonly ComboBox brightness = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
    private readonly Button apply = new Button { AutoSize = true, Text = "Применить и сохранить" };
    private readonly Button on = new Button { AutoSize = true, Text = "Включить" };
    private readonly Button off = new Button { AutoSize = true, Text = "Погасить" };
    private readonly Button install = new Button { AutoSize = true, Text = "Включить автоматику…" };
    private readonly Button disable = new Button { AutoSize = true, Text = "Отключить автоматику…" };
    private readonly CheckBox byBattery = new CheckBox { AutoSize = true, Text = "Цвет по заряду мыши" };
    private readonly Label automatic = new Label { AutoSize = true, MaximumSize = new Size(420, 0) };
    private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(420, 0) };
    private readonly Label battery = new Label { AutoSize = true, MaximumSize = new Size(420, 0) };
    private readonly Timer timer = new Timer { Interval = MouseBattery.PollIntervalMs };
    private LightingSettings active;
    private bool busy;
    private Color color;

    internal LightingWindow()
    {
        Text = "MCHOSE Dock Light";
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var content = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(18),
            MinimumSize = new Size(440, 0)
        };
        Controls.Add(content);
        content.Controls.Add(new Label { AutoSize = true, Text = "Подсветка док-станции", Margin = new Padding(3, 0, 3, 12) });
        content.Controls.Add(Row(colorButton, swatch, hex));
        brightness.Items.AddRange(new[] { "Минимальная", "Низкая", "Средняя", "Высокая", "Максимальная" });
        content.Controls.Add(Row(new Label { AutoSize = true, Text = "Яркость:", Margin = new Padding(3, 7, 6, 0) }, brightness));
        content.Controls.Add(Row(byBattery));
        content.Controls.Add(battery);
        content.Controls.Add(Row(on, off, apply));
        content.Controls.Add(Row(install, disable));
        content.Controls.Add(automatic);
        content.Controls.Add(status);
        var github = new LinkLabel { AutoSize = true, Text = "GitHub автора: wertix-x", Margin = new Padding(3, 10, 3, 0) };
        github.LinkClicked += delegate
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/wertix-x") { UseShellExecute = true });
            }
            catch (Win32Exception error)
            {
                status.Text = "Не удалось открыть GitHub: " + error.Message;
            }
        };
        content.Controls.Add(github);
        AcceptButton = apply;

        var saved = LightingSettings.Load();
        SetColor(saved.Color);
        brightness.SelectedIndex = saved.Brightness;
        byBattery.Checked = saved.ByBattery;
        RefreshServiceStatus();
        if (saved.ByBattery && !LightingSettings.IsPaused())
            active = saved;
        timer.Tick += async delegate
        {
            if (!busy)
                RefreshServiceStatus();
            await UpdateBattery();
        };
        timer.Start();
        Shown += async delegate { await UpdateBattery(); };
        FormClosed += delegate { timer.Dispose(); };

        colorButton.Click += delegate
        {
            using (var picker = new ColorDialog { Color = color, FullOpen = true, AnyColor = true })
            {
                if (picker.ShowDialog(this) == DialogResult.OK)
                    SetColor(picker.Color);
            }
        };
        on.Click += async delegate { await TurnOn(LightingSettings.Load(), false); };
        apply.Click += async delegate { await TurnOn(SelectedSettings(), true); };
        off.Click += async delegate
        {
            active = null;
            battery.Text = "";
            await RunAction(() =>
            {
                Program.SetManual(null);
                return "Подсветка погашена. Цвет для следующего запуска сохранён.";
            });
        };
        install.Click += async delegate { await ChangeAutomation(true); };
        disable.Click += async delegate { await ChangeAutomation(false); };
    }

    private async Task ChangeAutomation(bool enable)
    {
        if (busy)
            return;
        string prompt = enable
            ? "Включить автоматику подсветки? Windows запросит права администратора."
            : "Отключить автоматику подсветки? Служба остановится, подсветка погаснет. Ручное управление останется доступно. Windows запросит права администратора.";
        if (MessageBox.Show(this, prompt, "Автоматика подсветки", MessageBoxButtons.OKCancel,
            MessageBoxIcon.Information) != DialogResult.OK)
            return;

        await RunAction(() =>
        {
            var folder = AppDomain.CurrentDomain.BaseDirectory;
            var script = Path.Combine(folder, "Setup.ps1");
            if (!File.Exists(script))
                throw new FileNotFoundException("Открой программу из папки, где лежит Install.cmd.");

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -ExecutionPolicy RemoteSigned -File \"" + script + "\"" + (enable ? "" : " -Disable"))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = folder
            };
            try
            {
                using (var process = Process.Start(start))
                {
                    process.WaitForExit();
                    if (process.ExitCode != 0 || IsServiceRunning() != enable)
                        throw new IOException(enable ? "Не удалось включить автоматику." : "Не удалось отключить автоматику.");
                }
            }
            catch (Win32Exception error)
            {
                if (error.NativeErrorCode == 1223)
                    return "Действие отменено.";
                throw;
            }
            return enable ? "Автоматика включена." : "Автоматика отключена.";
        });
    }

    private async Task TurnOn(LightingSettings settings, bool save)
    {
        active = null;
        battery.Text = "";
        bool success = await RunAction(() =>
        {
            if (save)
                settings.Save();
            try
            {
                Program.SetManual(settings);
            }
            catch (Exception error)
            {
                throw new IOException((save ? "Настройки сохранены. " : "") + error.Message, error);
            }
            return save ? "Настройки сохранены и применены." : "Подсветка включена.";
        });
        if (success && settings.ByBattery)
        {
            active = settings;
            await UpdateBattery();
        }
    }

    private async Task UpdateBattery()
    {
        if (busy || active == null)
            return;

        busy = true;
        on.Enabled = off.Enabled = apply.Enabled = false;
        var settings = active;
        try
        {
            bool serviceRunning = IsServiceRunning();
            int? level = await Task.Run(() =>
            {
                int? percent = MouseBattery.ReadPercent();
                if (!serviceRunning && percent.HasValue)
                {
                    MagDock.WithAccess(dock =>
                    {
                        if (!LightingSettings.IsPaused() && dock.Read().Enabled)
                            return dock.Set(settings.ForLevel(percent));
                        return null;
                    });
                }
                return percent;
            });
            battery.Text = level.HasValue ? "Заряд мыши: " + level.Value + "%" :
                "Заряд недоступен. Цвет не меняется до следующего показания.";
        }
        catch (Exception error)
        {
            battery.Text = error.Message;
        }
        finally
        {
            busy = false;
            on.Enabled = off.Enabled = apply.Enabled = true;
        }
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
        row.Controls.AddRange(controls);
        return row;
    }

    private void SetColor(Color value)
    {
        color = value;
        swatch.BackColor = value;
        hex.Text = ColorTranslator.ToHtml(Color.FromArgb(value.R, value.G, value.B));
    }

    private LightingSettings SelectedSettings()
    {
        return new LightingSettings(color, (byte)brightness.SelectedIndex, byBattery.Checked);
    }

    private void RefreshServiceStatus()
    {
        string text;
        Color indicator = Color.DarkRed;
        bool enabled = false;
        bool canDisable = false;
        using (var service = new ServiceController { ServiceName = LightingService.Name })
        {
            try
            {
                bool running = service.Status == ServiceControllerStatus.Running;
                bool autoStart = service.StartType == ServiceStartMode.Automatic;
                canDisable = running || autoStart;
                enabled = running && autoStart;
                if (enabled)
                {
                    text = "Автоматика: включена";
                    indicator = Color.DarkGreen;
                }
                else
                    text = running ? "Автоматика: выключена (автозапуск службы отключён)" :
                        "Автоматика: выключена (служба не запущена)";
            }
            catch (InvalidOperationException error)
            {
                var cause = error.InnerException as Win32Exception;
                if (cause != null && cause.NativeErrorCode == 1060)
                    text = "Автоматика: выключена (служба не установлена)";
                else
                {
                    text = "Автоматика: не удалось проверить состояние службы";
                    indicator = SystemColors.ControlText;
                }
            }
            catch (Win32Exception)
            {
                text = "Автоматика: не удалось проверить состояние службы";
                indicator = SystemColors.ControlText;
            }
        }
        automatic.Text = text;
        automatic.ForeColor = indicator;
        install.Text = enabled ? "Обновить службу автоматики…" : "Включить автоматику…";
        disable.Enabled = canDisable;
    }

    private static bool IsServiceRunning()
    {
        using (var service = new ServiceController { ServiceName = LightingService.Name })
        {
            try { return service.Status == ServiceControllerStatus.Running; }
            catch (InvalidOperationException) { return false; }
        }
    }

    private async Task<bool> RunAction(Func<string> action)
    {
        busy = true;
        colorButton.Enabled = brightness.Enabled = byBattery.Enabled = apply.Enabled = off.Enabled = on.Enabled = install.Enabled = disable.Enabled = false;
        status.Text = "Подождите…";
        try
        {
            status.Text = await Task.Run(action);
            return true;
        }
        catch (Exception error)
        {
            status.Text = error.Message;
            return false;
        }
        finally
        {
            busy = false;
            colorButton.Enabled = brightness.Enabled = byBattery.Enabled = apply.Enabled = off.Enabled = on.Enabled = install.Enabled = true;
            RefreshServiceStatus();
        }
    }
}
