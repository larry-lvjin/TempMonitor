using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using TempMonitor.Core.Export;
using TempMonitor.Core.Models;
using TempMonitor.Services;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ProjectReleaseGuard;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace TempMonitor;

public sealed partial class MainWindow : Window
{
    private const string DefaultImageFolder = @"D:\TempMonitor图";
    private const int SamplingIntervalSeconds = 30;
    private const int Cmw500LteInstance = 1;

    private readonly TemperatureAcquisitionCoordinator _coordinator = new();
    private readonly ExcelTemperatureExporter _exporter = new();

    private readonly ObservableCollection<TemperatureReading> _uiReadings = new();
    private readonly List<TemperatureReading> _chronologicalReadings = new();

    private readonly DispatcherTimer _tickTimer = new();
    private AppWindow? _appWindow;
    private bool _isCmwConnectedOnce;
    private bool _isRunning;
    private bool _isSampling;
    private Task? _activeSampleTask;
    private int _remainingSeconds;
    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();

        ConfigureFluentWindowChrome();

        ReadingsListView.ItemsSource = _uiReadings;

        // CMW500 VISA presets matching KeepLTEConnect
        CmwVisaComboBox.Items.Add("TCPIP0::172.29.0.3::INSTR");
        CmwVisaComboBox.Items.Add("TCPIP0::169.254.117.127::INSTR");
        CmwVisaComboBox.SelectedIndex = 0;
        CmwVisaComboBox.Text = "TCPIP0::172.29.0.3::INSTR";

        ImageFolderTextBox.Text = DefaultImageFolder;
        ExcelPathTextBox.Text = System.IO.Path.Combine(
            DefaultImageFolder,
            $"TempReport_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");

        _tickTimer.Interval = TimeSpan.FromSeconds(1);
        _tickTimer.Tick += TickTimer_Tick;

        ReleaseStartupGate.RegisterAsyncSessionExpiredHandler(HandleSessionExpiredAsync);

        Closed += (_, _) =>
        {
            _tickTimer.Stop();
            _cts?.Cancel();
        };
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private void ApplyEmbeddedAppIcon(IntPtr hwnd)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            var large = new IntPtr[1];
            var small = new IntPtr[1];
            uint extracted = ExtractIconEx(exePath, 0, large, small, 1);
            if (extracted == 0) return;

            const uint WM_SETICON = 0x0080;
            if (large[0] != IntPtr.Zero)
            {
                SendMessage(hwnd, WM_SETICON, (IntPtr)1, large[0]); // ICON_BIG (Taskbar / Alt+Tab)
                _appWindow?.SetIcon(Win32Interop.GetIconIdFromIcon(large[0]));
            }
            if (small[0] != IntPtr.Zero)
            {
                SendMessage(hwnd, WM_SETICON, IntPtr.Zero, small[0]); // ICON_SMALL
            }
        }
        catch
        {
            // Keep default Win32 EXE icon
        }
    }

    private void ConfigureFluentWindowChrome()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            WindowId winId = Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(winId);
            ApplyEmbeddedAppIcon(hwnd);

            // Scale 1172x657 DIPs by actual window DPI (= 2344x1314 physical px at 200% DPI), clamped to display WorkArea
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
            int targetW = (int)Math.Round(1172 * scale);
            int targetH = (int)Math.Round(657 * scale);

            var display = DisplayArea.GetFromWindowId(winId, DisplayAreaFallback.Primary);
            if (display is not null)
            {
                var wa = display.WorkArea;
                targetW = Math.Min(targetW, (int)(wa.Width * 0.92));
                targetH = Math.Min(targetH, (int)(wa.Height * 0.92));
                _appWindow.Resize(new SizeInt32(targetW, targetH));
                _appWindow.Move(new PointInt32(
                    wa.X + (wa.Width - targetW) / 2,
                    wa.Y + (wa.Height - targetH) / 2));
            }
            else
            {
                _appWindow.Resize(new SizeInt32(targetW, targetH));
            }

            ApplyTitleBarTheme(isDark: true);
        }
        catch
        {
            // Graceful fallback on older Windows builds
        }
    }

    private void ApplyTitleBarTheme(bool isDark)
    {
        if (_appWindow is null || !AppWindowTitleBar.IsCustomizationSupported()) return;

        var tb = _appWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = isDark ? Colors.White : Colors.Black;
        tb.ButtonInactiveForegroundColor = isDark
            ? ColorHelper.FromArgb(160, 255, 255, 255)
            : ColorHelper.FromArgb(160, 0, 0, 0);
        tb.ButtonHoverBackgroundColor = isDark
            ? ColorHelper.FromArgb(24, 255, 255, 255)
            : ColorHelper.FromArgb(20, 0, 0, 0);
        tb.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (MonitorView is null || SettingsView is null) return;
        string? tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        bool showSettings = string.Equals(tag, "Settings", StringComparison.Ordinal);

        MonitorView.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
        SettingsView.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
    }

    private string Cmw500VisaAddress =>
        (CmwVisaComboBox.Text ?? CmwVisaComboBox.SelectedItem?.ToString() ?? string.Empty).Trim();

    private string ImageFolderPath
    {
        get
        {
            string p = ImageFolderTextBox.Text?.Trim() ?? string.Empty;
            return string.IsNullOrWhiteSpace(p) ? DefaultImageFolder : p;
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (ReleaseStartupGate.IsSessionExpired) return;

        string visa = Cmw500VisaAddress;
        if (string.IsNullOrWhiteSpace(visa))
        {
            return;
        }

        ConnectButton.IsEnabled = false;
        ConnectLabel.Text = "Connecting…";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (ok, _, rrc) = await _coordinator.ConnectCmw500Async(visa, Cmw500LteInstance, cts.Token);
            _isCmwConnectedOnce = ok;

            ConnectLabel.Text = ok ? "Connected" : "Connect";

            if (rrc is not null)
            {
                UpdateCmwStatusCard(rrc.IsConnected, rrc.RawRrcState);
            }
            else if (!ok)
            {
                UpdateCmwStatusCard(false, "ERROR");
            }
        }
        finally
        {
            ConnectButton.IsEnabled = !_isRunning;
        }
    }

    private async void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) StopAcquisition();
        else await StartAcquisitionAsync();
    }

    private async Task StartAcquisitionAsync()
    {
        if (ReleaseStartupGate.IsSessionExpired) return;

        string folder = ImageFolderPath;
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch
        {
            return;
        }

        if (!_isCmwConnectedOnce && !string.IsNullOrWhiteSpace(Cmw500VisaAddress))
        {
            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var (ok, _, rrc) = await _coordinator.ConnectCmw500Async(Cmw500VisaAddress, Cmw500LteInstance, probeCts.Token);
            _isCmwConnectedOnce = ok;
            if (rrc is not null) UpdateCmwStatusCard(rrc.IsConnected, rrc.RawRrcState);
        }

        _isRunning = true;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        StartStopLabel.Text = "Stop";
        StartStopIcon.Glyph = "\uE71A";
        TitleStatusDot.Fill = new SolidColorBrush(ColorHelper.FromArgb(255, 34, 197, 94));
        TitleStatusText.Text = "监控中";

        SetConfigControlsEnabled(false);

        _remainingSeconds = SamplingIntervalSeconds;
        UpdateCountdownLabel();
        _tickTimer.Start();

        await ExecuteSampleAsync();
    }

    private void StopAcquisition()
    {
        _isRunning = false;
        _tickTimer.Stop();
        _cts?.Cancel();

        StartStopLabel.Text = "Start";
        StartStopIcon.Glyph = "\uE768";
        TitleStatusDot.Fill = new SolidColorBrush(Colors.SlateGray);
        TitleStatusText.Text = "已停止";
        CountdownText.Text = string.Empty;

        SetConfigControlsEnabled(true);
    }

    private void SetConfigControlsEnabled(bool enabled)
    {
        ConnectButton.IsEnabled = enabled;
        CmwVisaComboBox.IsEnabled = enabled;
        ImageFolderTextBox.IsEnabled = enabled;
        ExcelPathTextBox.IsEnabled = enabled;
    }

    private async void TickTimer_Tick(object? sender, object e)
    {
        if (!_isRunning) return;

        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            _remainingSeconds = SamplingIntervalSeconds;
            UpdateCountdownLabel();
            await ExecuteSampleAsync();
        }
        else
        {
            UpdateCountdownLabel();
        }
    }

    private void UpdateCountdownLabel()
    {
        CountdownText.Text = _isRunning ? $"· {_remainingSeconds}s" : string.Empty;
    }

    private async Task ExecuteSampleAsync()
    {
        if (_isSampling || ReleaseStartupGate.IsSessionExpired) return;
        _isSampling = true;

        var task = ExecuteSampleCoreAsync();
        _activeSampleTask = task;
        try
        {
            await task;
        }
        finally
        {
            _activeSampleTask = null;
            _isSampling = false;
        }
    }

    private async Task ExecuteSampleCoreAsync()
    {
        try
        {
            var token = _cts?.Token ?? CancellationToken.None;
            int nextIndex = _chronologicalReadings.Count + 1;

            var outcome = await _coordinator.AcquireOnceAsync(
                nextIndex,
                ImageFolderPath,
                Cmw500VisaAddress,
                Cmw500LteInstance,
                token);

            if (outcome.Reading is not null)
            {
                await RecordReadingAndExportAsync(outcome.Reading);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped
        }
        catch
        {
            // Ignore transient sampling error; next 30s tick retries automatically
        }
    }

    private async Task RecordReadingAndExportAsync(TemperatureReading reading)
    {
        _chronologicalReadings.Add(reading);
        _uiReadings.Insert(0, reading);

        MaxTempValueText.Text = reading.MaxTempText;
        MinTempValueText.Text = reading.MinTempText;
        DeltaTempValueText.Text = reading.DeltaTempText;
        UpdateCmwStatusCard(reading.Cmw500Connected, reading.Cmw500RrcRaw);

        string xlsxPath = ExcelPathTextBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(xlsxPath))
        {
            xlsxPath = System.IO.Path.Combine(ImageFolderPath, $"TempReport_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
            ExcelPathTextBox.Text = xlsxPath;
        }

        var snapshot = _chronologicalReadings.ToList();
        await Task.Run(() => _exporter.SaveWorkbook(xlsxPath, snapshot));
    }

    private void UpdateCmwStatusCard(bool connected, string rawRrc)
    {
        var color = connected
            ? ColorHelper.FromArgb(255, 34, 197, 94)  // Green
            : ColorHelper.FromArgb(255, 239, 68, 68); // Red
        var brush = new SolidColorBrush(color);

        string label = connected ? "连接" : "断开";
        CmwStatusValueText.Text = label;
        CmwStatusValueText.Foreground = brush;
        CmwStatusCardBorder.BorderBrush = brush;

        SidebarCmwStateText.Text = $"{label} ({rawRrc})";
        SidebarCmwStateText.Foreground = brush;
        SidebarCountText.Text = $"{_chronologicalReadings.Count} 条记录";
    }

    private async void BrowseImageFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ImageFolderTextBox.Text = folder.Path;
            ExcelPathTextBox.Text = System.IO.Path.Combine(
                folder.Path,
                $"TempReport_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
        }
    }

    private async void BrowseExcelPathButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"TempReport_{DateTime.Now:yyyyMMdd_HHmmss}"
        };
        picker.FileTypeChoices.Add("Excel 工作簿 (*.xlsx)", new List<string> { ".xlsx" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSaveFileAsync();
        if (file is not null)
        {
            ExcelPathTextBox.Text = file.Path;
        }
    }

    private async Task HandleSessionExpiredAsync(CancellationToken ct)
    {
        _isRunning = false;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    _tickTimer.Stop();
                    ConnectButton.IsEnabled = false;
                    StartStopButton.IsEnabled = false;
                }
                catch { }
            });
        }
        catch { }

        try { _cts?.Cancel(); } catch { }

        var active = _activeSampleTask;
        if (active is not null)
        {
            try { await active.WaitAsync(ct).ConfigureAwait(false); } catch { }
        }

        try
        {
            var snapshot = new List<TemperatureReading>();
            string xlsxPath = string.Empty;
            using var readDone = new ManualResetEventSlim(false);

            if (DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    snapshot = _chronologicalReadings.ToList();
                    xlsxPath = ExcelPathTextBox.Text?.Trim() ?? string.Empty;
                }
                catch { }
                finally { readDone.Set(); }
            }))
            {
                readDone.Wait(TimeSpan.FromSeconds(3), ct);
            }

            if (snapshot.Count > 0 && !string.IsNullOrWhiteSpace(xlsxPath))
            {
                _exporter.SaveWorkbook(xlsxPath, snapshot);
            }
        }
        catch
        {
            // Keep shutdown silent and bounded
        }
    }
}
