using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WindowsDynamicIsland.Models;
using WindowsDynamicIsland.Services;
using Color = System.Windows.Media.Color;

namespace WindowsDynamicIsland;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action<AppSettings> _onSettingsChanged;
    private readonly Action _onResetPosition;
    private readonly Action? _onTestNotification;
    private readonly Func<bool> _getStartupEnabled;
    private readonly Action<bool> _setStartupEnabled;
    private bool _loading = true;

    public SettingsWindow(
        AppSettings settings,
        Action<AppSettings> onSettingsChanged,
        Action onResetPosition,
        Func<bool> getStartupEnabled,
        Action<bool> setStartupEnabled,
        Action? onTestNotification = null)
    {
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;
        _onResetPosition = onResetPosition;
        _getStartupEnabled = getStartupEnabled;
        _setStartupEnabled = setStartupEnabled;
        _onTestNotification = onTestNotification;

        InitializeComponent();
        LoadValuesToControls();
    }

    private void LoadValuesToControls()
    {
        _loading = true;

        CornerSlider.Value = Math.Clamp(_settings.CornerRadiusMax, 16, 36);
        BlurSlider.Value = Math.Clamp(_settings.BackdropBlurRadius, 0, 32);
        OpacitySlider.Value = Math.Clamp(_settings.BackdropOpacity * 100.0, 0, 100);
        DarknessSlider.Value = Math.Clamp(_settings.BackdropDarkness * 100.0, 20, 90);
        SensSlider.Value = Math.Clamp(_settings.VisualizerSensitivity * 100.0, 50, 200);
        LyricsOffsetSlider.Value = Math.Clamp(Math.Round(_settings.LyricsOffsetSeconds * 10.0), -40, 40);
        PomoFocusSlider.Value = Math.Clamp(_settings.PomodoroFocusMinutes, 5, 90);
        PomoBreakSlider.Value = Math.Clamp(_settings.PomodoroBreakMinutes, 1, 30);
        NotifDurSlider.Value = Math.Clamp(Math.Round(_settings.NotificationDurationSeconds * 10.0), 30, 100);

        LockPosCheck.IsChecked = _settings.LockPosition;
        AutoHideFsCheck.IsChecked = _settings.AutoHideOnFullscreen;
        LiveLyricsCheck.IsChecked = _settings.ShowLiveLyrics;
        AnimateArtCheck.IsChecked = _settings.AnimateAlbumArt;
        LiveVideoCheck.IsChecked = _settings.LiveVideoBackdrop;
        SystemHudCheck.IsChecked = _settings.ShowSystemLiveHud;
        ShowAppNotifCheck.IsChecked = _settings.ShowAppNotifications;
        FilterSysNotifCheck.IsChecked = _settings.FilterSystemNotifications;
        PrivacyCheck.IsChecked = _settings.ShowPrivacyIndicator;
        DownloadCheck.IsChecked = _settings.ShowDownloadActivity;
        BluetoothCheck.IsChecked = _settings.ShowBluetoothHud;
        ReminderCheck.IsChecked = _settings.ScheduleReminders;
        ReminderSlider.Value = Math.Clamp(_settings.ScheduleReminderMinutes, 5, 60);
        IcsUrlTextBox.Text = _settings.ScheduleIcsUrl;
        GeminiModelTextBox.Text = _settings.GeminiModel;
        GeminiKeyStatus.Text = string.IsNullOrEmpty(_settings.GeminiApiKeyProtected) ? "Chưa có key" : "Đã lưu key ✓ (dán key mới để thay)";
        ShowIdleWpCheck.IsChecked = _settings.ShowIdleWallpaper;
        ShowWeatherCheck.IsChecked = _settings.ShowWeather;
        StartupCheck.IsChecked = _getStartupEnabled();

        GreetingTextBox.Text = _settings.IdleGreeting;
        WeatherCityTextBox.Text = _settings.WeatherCity;
        UpdateWallpaperPathLabel();
        UpdateSliderLabels();
        HighlightActiveSegmentButtons();

        _loading = false;
    }

    private void UpdateSliderLabels()
    {
        CornerValText.Text = $"{(int)CornerSlider.Value} px";
        BlurValText.Text = $"{(int)BlurSlider.Value} px";
        OpacityValText.Text = $"{(int)OpacitySlider.Value}%";
        DarknessValText.Text = $"{(int)DarknessSlider.Value}%";
        SensValText.Text = $"{SensSlider.Value / 100.0:F2}x";
        double offSec = LyricsOffsetSlider.Value / 10.0;
        LyricsOffsetValText.Text = offSec > 0 ? $"+{offSec:F1}s" : $"{offSec:F1}s";
        PomoFocusValText.Text = $"{(int)PomoFocusSlider.Value} phút";
        PomoBreakValText.Text = $"{(int)PomoBreakSlider.Value} phút";
        NotifDurValText.Text = $"{NotifDurSlider.Value / 10.0:F1}s";
        ReminderValText.Text = $"{(int)ReminderSlider.Value} phút";
    }

    private void UpdateWallpaperPathLabel()
    {
        IdleWpPathText.Text = string.IsNullOrWhiteSpace(_settings.IdleWallpaperPath)
            ? "Ảnh nền: (Chưa chọn)"
            : $"Ảnh nền: {Path.GetFileName(_settings.IdleWallpaperPath)}";
    }

    private void HighlightActiveSegmentButtons()
    {
        var activeBg = new SolidColorBrush(Color.FromRgb(10, 132, 255));
        var activeFg = System.Windows.Media.Brushes.White;
        var idleBg = System.Windows.Media.Brushes.Transparent;
        var idleFg = new SolidColorBrush(Color.FromArgb(186, 255, 255, 255));

        void StyleGroup(System.Windows.Controls.Button[] btns, string current)
        {
            foreach (var b in btns)
            {
                bool on = string.Equals(b.Tag?.ToString(), current, StringComparison.OrdinalIgnoreCase);
                b.Background = on ? activeBg : idleBg;
                b.Foreground = on ? activeFg : idleFg;
            }
        }

        StyleGroup(new[] { ScaleCompactBtn, ScaleStandardBtn, ScaleLargeBtn }, _settings.ScalePreset);
        StyleGroup(new[] { DodgeAutoTuckBtn, DodgeAltOnlyBtn, DodgeOffBtn }, _settings.TopTabDodgeMode);
        StyleGroup(new[] { VizBars5Btn, VizMirror7Btn, VizWave9Btn }, _settings.VisualizerStyle);
        StyleGroup(new[] { ColorArtBtn, ColorRainbowBtn, ColorCustomBtn }, _settings.VisualizerColorMode);
        StyleGroup(new[] { BorderAuroraBtn, BorderBassBtn, BorderMinimalBtn }, _settings.BorderStyle);
    }

    private void PushLiveChanges()
    {
        if (_loading) return;
        _onSettingsChanged(_settings);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void ScaleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string preset)
        {
            _settings.ScalePreset = preset;
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void TopTabDodgeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string mode)
        {
            _settings.TopTabDodgeMode = mode;
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void VizStyleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string style)
        {
            _settings.VisualizerStyle = style;
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void ColorModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string mode)
        {
            _settings.VisualizerColorMode = mode;
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void BorderStyleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string style)
        {
            _settings.BorderStyle = style;
            _settings.BassGlowBorder = style != "Minimal";
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void SwatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string hex)
        {
            _settings.CustomAccentHex = hex;
            _settings.VisualizerColorMode = "Custom";
            HighlightActiveSegmentButtons();
            PushLiveChanges();
        }
    }

    private void AnySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _settings.CornerRadiusMax = CornerSlider.Value;
        _settings.BackdropBlurRadius = BlurSlider.Value;
        _settings.BackdropOpacity = OpacitySlider.Value / 100.0;
        _settings.BackdropDarkness = DarknessSlider.Value / 100.0;
        _settings.VisualizerSensitivity = SensSlider.Value / 100.0;
        _settings.LyricsOffsetSeconds = Math.Round(LyricsOffsetSlider.Value) / 10.0;
        _settings.PomodoroFocusMinutes = (int)PomoFocusSlider.Value;
        _settings.PomodoroBreakMinutes = (int)PomoBreakSlider.Value;
        _settings.NotificationDurationSeconds = Math.Round(NotifDurSlider.Value) / 10.0;
        _settings.ScheduleReminderMinutes = (int)ReminderSlider.Value;

        UpdateSliderLabels();
        PushLiveChanges();
    }

    private void AnyCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.LockPosition = LockPosCheck.IsChecked == true;
        _settings.AutoHideOnFullscreen = AutoHideFsCheck.IsChecked == true;
        _settings.ShowLiveLyrics = LiveLyricsCheck.IsChecked == true;
        _settings.AnimateAlbumArt = AnimateArtCheck.IsChecked == true;
        _settings.LiveVideoBackdrop = LiveVideoCheck.IsChecked == true;
        _settings.ShowSystemLiveHud = SystemHudCheck.IsChecked == true;
        _settings.ShowAppNotifications = ShowAppNotifCheck.IsChecked == true;
        _settings.FilterSystemNotifications = FilterSysNotifCheck.IsChecked == true;
        _settings.ShowPrivacyIndicator = PrivacyCheck.IsChecked == true;
        _settings.ShowDownloadActivity = DownloadCheck.IsChecked == true;
        _settings.ShowBluetoothHud = BluetoothCheck.IsChecked == true;
        _settings.ScheduleReminders = ReminderCheck.IsChecked == true;
        _settings.ShowIdleWallpaper = ShowIdleWpCheck.IsChecked == true;
        _settings.ShowWeather = ShowWeatherCheck.IsChecked == true;
        PushLiveChanges();
    }

    private void GreetingTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        _settings.IdleGreeting = GreetingTextBox.Text;
        PushLiveChanges();
    }

    private void WeatherCityTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        _settings.WeatherCity = WeatherCityTextBox.Text;
        PushLiveChanges();
    }

    private void IcsUrlTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        _settings.ScheduleIcsUrl = IcsUrlTextBox.Text.Trim();
        IcsStatusText.Text = _settings.ScheduleIcsUrl.Length == 0 ? "" : "Sẽ đồng bộ trong vài giây...";
        PushLiveChanges();
    }

    private void GeminiModelTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        string m = GeminiModelTextBox.Text.Trim();
        _settings.GeminiModel = m.Length == 0 ? Services.GeminiService.DefaultModel : m;
        PushLiveChanges();
    }

    private void SaveGeminiKeyBtn_Click(object sender, RoutedEventArgs e)
    {
        string key = GeminiKeyBox.Password.Trim();
        if (key.Length < 20)
        {
            GeminiKeyStatus.Text = "Key có vẻ chưa đủ (key Gemini thường bắt đầu bằng \"AIza\")";
            return;
        }
        _settings.GeminiApiKeyProtected = WindowsDynamicIsland.Services.GeminiService.Protect(key);
        GeminiKeyBox.Password = "";
        GeminiKeyStatus.Text = "Đã lưu key ✓ (mã hóa DPAPI, chỉ tài khoản Windows này đọc được)";
        PushLiveChanges();
    }

    private void PickWallpaperBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn ảnh hoặc Video MP4 nền trạng thái chờ",
            Filter = "Ảnh & Video (*.mp4;*.wmv;*.gif;*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.mp4;*.wmv;*.gif;*.png;*.jpg;*.jpeg;*.webp;*.bmp|Tất cả file (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            _settings.IdleWallpaperPath = dlg.FileName;
            _settings.ShowIdleWallpaper = true;
            ShowIdleWpCheck.IsChecked = true;
            UpdateWallpaperPathLabel();
            PushLiveChanges();
        }
    }

    private void UseFurinaVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        string localMp4 = Path.Combine(SettingsService.AppDataDir, "furina_idle.mp4");
        if (File.Exists(localMp4))
        {
            _settings.IdleWallpaperPath = localMp4;
            _settings.ShowIdleWallpaper = true;
            ShowIdleWpCheck.IsChecked = true;
            UpdateWallpaperPathLabel();
            PushLiveChanges();
        }
        else
        {
            System.Windows.MessageBox.Show(
                "Không tìm thấy video Furina trên máy này. Hãy bấm 'Chọn ảnh / MP4...' để chọn video MP4 hoặc ảnh bất kỳ!",
                "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void UseFurinaBtn_Click(object sender, RoutedEventArgs e)
    {
        string localFurina = Path.Combine(SettingsService.AppDataDir, "furina_idle.png");
        if (File.Exists(localFurina))
        {
            _settings.IdleWallpaperPath = localFurina;
            _settings.ShowIdleWallpaper = true;
            ShowIdleWpCheck.IsChecked = true;
            UpdateWallpaperPathLabel();
            PushLiveChanges();
        }
        else
        {
            System.Windows.MessageBox.Show(
                "Không tìm thấy ảnh Furina mặc định trên máy này. Bạn hãy dùng nút 'Chọn ảnh nền từ máy...' để chọn ảnh anime bất kỳ nhé!",
                "Dynamic Island",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void ClearWallpaperBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.IdleWallpaperPath = "";
        UpdateWallpaperPathLabel();
        PushLiveChanges();
    }

    private void StartupCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _setStartupEnabled(StartupCheck.IsChecked == true);
    }

    private void ResetPosBtn_Click(object sender, RoutedEventArgs e) => _onResetPosition();

    private void TestNotifBtn_Click(object sender, RoutedEventArgs e) => _onTestNotification?.Invoke();

    private void ResetDefaultsBtn_Click(object sender, RoutedEventArgs e)
    {
        var fresh = new AppSettings
        {
            SavedLeft = _settings.SavedLeft,
            SavedTop = _settings.SavedTop,
            ShelfFiles = _settings.ShelfFiles,
            IdleWallpaperPath = _settings.IdleWallpaperPath,
            IdleGreeting = _settings.IdleGreeting
        };

        _settings.ScalePreset = fresh.ScalePreset;
        _settings.CornerRadiusMax = fresh.CornerRadiusMax;
        _settings.BackdropBlurRadius = fresh.BackdropBlurRadius;
        _settings.BackdropOpacity = fresh.BackdropOpacity;
        _settings.BackdropDarkness = fresh.BackdropDarkness;
        _settings.LockPosition = fresh.LockPosition;
        _settings.AutoHideOnFullscreen = fresh.AutoHideOnFullscreen;
        _settings.TopTabDodgeMode = fresh.TopTabDodgeMode;
        _settings.VisualizerStyle = fresh.VisualizerStyle;
        _settings.VisualizerColorMode = fresh.VisualizerColorMode;
        _settings.CustomAccentHex = fresh.CustomAccentHex;
        _settings.VisualizerSensitivity = fresh.VisualizerSensitivity;
        _settings.BorderStyle = fresh.BorderStyle;
        _settings.BassGlowBorder = fresh.BassGlowBorder;
        _settings.ShowLiveLyrics = fresh.ShowLiveLyrics;
        _settings.LyricsOffsetSeconds = fresh.LyricsOffsetSeconds;
        _settings.AnimateAlbumArt = fresh.AnimateAlbumArt;
        _settings.LiveVideoBackdrop = fresh.LiveVideoBackdrop;
        _settings.ShowSystemLiveHud = fresh.ShowSystemLiveHud;
        _settings.ShowAppNotifications = fresh.ShowAppNotifications;
        _settings.FilterSystemNotifications = fresh.FilterSystemNotifications;
        _settings.NotificationDurationSeconds = fresh.NotificationDurationSeconds;
        _settings.ShowPrivacyIndicator = fresh.ShowPrivacyIndicator;
        _settings.ShowDownloadActivity = fresh.ShowDownloadActivity;
        _settings.ShowBluetoothHud = fresh.ShowBluetoothHud;
        _settings.ScheduleReminders = fresh.ScheduleReminders;
        _settings.ScheduleReminderMinutes = fresh.ScheduleReminderMinutes;
        _settings.ShowWeather = fresh.ShowWeather;
        _settings.ShowIdleWallpaper = fresh.ShowIdleWallpaper;
        _settings.PomodoroFocusMinutes = fresh.PomodoroFocusMinutes;
        _settings.PomodoroBreakMinutes = fresh.PomodoroBreakMinutes;

        LoadValuesToControls();
        PushLiveChanges();
    }
}
