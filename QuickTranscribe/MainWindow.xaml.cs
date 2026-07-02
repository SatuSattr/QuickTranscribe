using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NAudio.Wave;

namespace QuickTranscribe
{
    public enum AppState
    {
        Recording,
        EditTranscript,
        Settings
    }

    public partial class MainWindow : Window
    {
        // State variables
        private AppState _currentState = AppState.Recording;
        private bool _isRecording = false;
        private bool _isPaused = false;
        private bool _isAppendMode = false;
        private bool _shouldTranscribe = false;
        private bool _maxDurationReached = false;
        private string? _tempWavFile;
        
        // Audio classes
        private WaveInEvent? _waveIn;
        private WaveFileWriter? _waveWriter;
        private DispatcherTimer? _recordingTimer;
        private TimeSpan _recordingDuration;
        
        // Session tracking
        private double _sessionDurationSeconds = 0;
        private double _sessionCostUsd = 0;
        
        // Visualizer heights
        private readonly double[] _targetHeights = new double[16];
        
        // Windows API for Hotkey and Tray Icon
        private const int HOTKEY_ID = 9000;
        private IntPtr _windowHandle = IntPtr.Zero;
        private HwndSource? _hwndSource;
        private bool _isExiting = false;
        
        private System.Windows.Forms.NotifyIcon? _notifyIcon;

        // Shared across the app lifetime: creating a new HttpClient per request leaks
        // sockets/handles (TIME_WAIT) and grows memory under repeated use.
        private static readonly HttpClient _httpClient = new HttpClient();

        // Reused by the visualizer, which fires ~40x/sec while recording.
        private static readonly Random _rand = new Random();

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private static void MinimizeMemory()
        {
            // Request a single, non-blocking collection when the app goes idle (to tray /
            // after transcription). We deliberately do NOT call SetProcessWorkingSetSize:
            // trimming the working set only pushes pages out to the pagefile, and they fault
            // straight back into RAM the moment the app is used again. That trim/refault
            // cycle is exactly what looks like memory "growing back" in Task Manager.
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }
            catch
            {
                // Ignore
            }
        }

        private readonly Dictionary<string, double> _exchangeRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            { "USD", 1.0 },
            { "IDR", 16350.0 }, // Fallback exchange rate
            { "EUR", 0.93 },
            { "JPY", 160.0 }
        };

        private async Task FetchExchangeRatesAsync()
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                {
                    var response = await _httpClient.GetAsync("https://open.er-api.com/v6/latest/USD", cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var json = await response.Content.ReadAsStringAsync();
                        using (var doc = System.Text.Json.JsonDocument.Parse(json))
                        {
                            if (doc.RootElement.TryGetProperty("rates", out var ratesProp))
                            {
                                foreach (var prop in ratesProp.EnumerateObject())
                                {
                                    if (prop.Value.TryGetDouble(out double val))
                                    {
                                        _exchangeRates[prop.Name] = val;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fallback
            }

            Dispatcher.Invoke(() => UpdateStatsDisplay());
        }

        public MainWindow()
        {
            InitializeComponent();
            
            // Set up settings default if empty
            if (string.IsNullOrEmpty(Properties.Settings.Default.ApiUrl))
            {
                Properties.Settings.Default.ApiUrl = "https://api.openai.com/v1";
                Properties.Settings.Default.Save();
            }
            if (string.IsNullOrEmpty(Properties.Settings.Default.ModelName))
            {
                Properties.Settings.Default.ModelName = "whisper-large-v3-turbo";
                Properties.Settings.Default.Save();
            }
            if (Properties.Settings.Default.MaxDuration <= 0)
            {
                Properties.Settings.Default.MaxDuration = 600;
                Properties.Settings.Default.Save();
            }
            if (Properties.Settings.Default.ApiCostPerHour <= 0)
            {
                Properties.Settings.Default.ApiCostPerHour = 0.04;
                Properties.Settings.Default.Save();
            }
            if (string.IsNullOrEmpty(Properties.Settings.Default.DisplayCurrency))
            {
                Properties.Settings.Default.DisplayCurrency = "IDR";
                Properties.Settings.Default.Save();
            }

            // Auto-repair registry startup path in case exe was moved
            if (Properties.Settings.Default.LaunchOnStartup)
            {
                SetLaunchOnStartup(true);
            }
            
            // Set up visualizer height arrays
            for (int i = 0; i < 16; i++)
            {
                _targetHeights[i] = 4;
            }
            
            // Initialize recording timer (tick every 100ms)
            _recordingTimer = new DispatcherTimer();
            _recordingTimer.Interval = TimeSpan.FromMilliseconds(100);
            _recordingTimer.Tick += RecordingTimer_Tick;
            
            // Initialize System Tray
            InitializeTrayIcon();
            
            // Initialize view state
            SetAppState(AppState.Recording);
            UpdateStatsDisplay();

            // Fetch live exchange rates in the background
            _ = FetchExchangeRatesAsync();

            // Perform initial memory optimization sweep
            MinimizeMemory();
        }

        // --- Custom Title Bar Drag and Window Control ---
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                this.DragMove();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            // Close button hides to tray instead of exiting
            this.Hide();
            if (_isRecording)
            {
                StopRecording(false);
            }
            MinimizeMemory();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_isExiting)
            {
                e.Cancel = true;
                this.Hide();
                if (_isRecording)
                {
                    StopRecording(false);
                }
                MinimizeMemory();
            }
            else
            {
                base.OnClosing(e);
            }
        }

        private void InitializeTrayIcon()
        {
            _notifyIcon = new System.Windows.Forms.NotifyIcon();
            
            try
            {
                var iconUri = new Uri("pack://application:,,,/quicktranscribe.ico", UriKind.Absolute);
                var streamInfo = System.Windows.Application.GetResourceStream(iconUri);
                if (streamInfo != null)
                {
                    using (var stream = streamInfo.Stream)
                    {
                        _notifyIcon.Icon = new System.Drawing.Icon(stream);
                    }
                }
                else
                {
                    _notifyIcon.Icon = CreateMinimalistTrayIcon();
                }
            }
            catch
            {
                _notifyIcon.Icon = CreateMinimalistTrayIcon();
            }
            
            _notifyIcon.Text = $"Quick Transcribe ({HotkeyToString()})";
            _notifyIcon.Visible = true;

            var contextMenu = new System.Windows.Forms.ContextMenuStrip();
            contextMenu.Items.Add($"Start Recording ({HotkeyToString()})", null, (s, e) => ShowWindowAndStartRecording());
            contextMenu.Items.Add("API Settings", null, (s, e) => ShowSettings());
            contextMenu.Items.Add("-"); // Separator
            contextMenu.Items.Add("Exit", null, (s, e) => ExitApplication());

            _notifyIcon.ContextMenuStrip = contextMenu;
            _notifyIcon.DoubleClick += (s, e) => ShowWindowAndStartRecording();
        }

        private System.Drawing.Icon CreateMinimalistTrayIcon()
        {
            // Draw a minimalist black-and-white microphone icon dynamically
            using (var bitmap = new System.Drawing.Bitmap(16, 16))
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                g.Clear(System.Drawing.Color.Transparent);
                
                // Draw a sleek white microphone shape inside a dark circle
                using (var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(18, 18, 18)))
                {
                    g.FillEllipse(brush, 1, 1, 14, 14);
                }
                
                using (var pen = new System.Drawing.Pen(System.Drawing.Color.White, 1.2f))
                {
                    // Center mic U-shape
                    g.DrawArc(pen, 5, 4, 6, 6, 0, 180);
                    // Stand vertical line
                    g.DrawLine(pen, 8, 10, 8, 13);
                    // Stand base horizontal line
                    g.DrawLine(pen, 5, 13, 11, 13);
                }
                
                IntPtr hIcon = bitmap.GetHicon();
                try
                {
                    // FromHandle does not own the handle; Clone() produces an independent
                    // managed copy so we can safely destroy the original GDI handle below
                    // (otherwise we either leak the handle or return an icon that becomes
                    // invalid once the handle is destroyed).
                    using (var tempIcon = System.Drawing.Icon.FromHandle(hIcon))
                    {
                        return (System.Drawing.Icon)tempIcon.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void ShowWindowAndStartRecording()
        {
            Dispatcher.Invoke(() =>
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
                this.Focus();
                
                // Start a fresh recording session
                StartRecording(false);
            });
        }

        private void ShowSettings()
        {
            Dispatcher.Invoke(() =>
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
                this.Focus();
                
                SetAppState(AppState.Settings);
            });
        }

        public void ShowAndActivate()
        {
            Dispatcher.Invoke(() =>
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
                this.Focus();
            });
        }

        private void ExitApplication()
        {
            _isExiting = true;
            
            // Clean up resources
            UnregisterGlobalHotkey();
            
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            
            if (_isRecording)
            {
                StopRecording(false);
            }
            
            this.Close();
            System.Windows.Application.Current.Shutdown();
        }

        // --- Global Hotkey Registration ---
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            
            var helper = new WindowInteropHelper(this);
            _windowHandle = helper.Handle;
            _hwndSource = HwndSource.FromHwnd(_windowHandle);
            _hwndSource.AddHook(HwndHook);
            
            RegisterGlobalHotkey();
        }

        private void RegisterGlobalHotkey()
        {
            uint modifiers = (uint)Properties.Settings.Default.HotkeyModifiers;
            uint vk = (uint)Properties.Settings.Default.HotkeyKey;

            if (modifiers == 0 && vk == 0) return;

            bool registered = RegisterHotKey(_windowHandle, HOTKEY_ID, modifiers, vk);
        }

        private void UnregisterGlobalHotkey()
        {
            if (_windowHandle != IntPtr.Zero)
            {
                UnregisterHotKey(_windowHandle, HOTKEY_ID);
            }
        }

        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            const int WM_COPYDATA = 0x004A;

            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                OnHotkeyTriggered();
                handled = true;
            }
            else if (msg == WM_COPYDATA)
            {
                ShowAndActivate();
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void OnHotkeyTriggered()
        {
            if (this.Visibility != Visibility.Visible || _currentState != AppState.Recording)
            {
                ShowWindowAndStartRecording();
            }
            else
            {
                this.Activate();
                this.Focus();
                if (!_isRecording)
                {
                    StartRecording(false);
                }
            }
        }

        // --- App State Management ---
        private void SetAppState(AppState state)
        {
            _currentState = state;

            // Clear panel visibility
            RecordingPanel.Visibility = Visibility.Collapsed;
            TranscriptionPanel.Visibility = Visibility.Collapsed;
            SettingsPanel.Visibility = Visibility.Collapsed;
            
            HideSearchPanel();

            // Swap NotesButton / BackButton based on state
            if (NotesButton != null)
                NotesButton.Visibility = state == AppState.EditTranscript ? Visibility.Collapsed : Visibility.Visible;
            if (BackButton != null)
                BackButton.Visibility = state == AppState.EditTranscript ? Visibility.Visible : Visibility.Collapsed;

            switch (state)
            {
                case AppState.Recording:
                    this.Width = 280;
                    this.Height = 244;
                    RecordingPanel.Visibility = Visibility.Visible;
                    TimerTextBlock.Text = "00:00.0";
                    UpdateRecordingUI();
                    break;
                    
                case AppState.EditTranscript:
                    this.Width = 385;
                    this.Height = 384;
                    TranscriptionPanel.Visibility = Visibility.Visible;
                    
                    TranscriptTextBox.Focus();
                    TranscriptTextBox.CaretIndex = TranscriptTextBox.Text.Length;
                    break;
                    
                case AppState.Settings:
                    this.Width = 280;
                    this.Height = 450;
                    SettingsPanel.Visibility = Visibility.Visible;
                    LoadSettings();
                    break;
            }
        }

        private void CenterWindow()
        {
            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            this.Left = (screenWidth - this.Width) / 2;
            this.Top = (screenHeight - this.Height) / 2;
        }

        private void SetLoading(bool isLoading, string message = "Transcribing...")
        {
            LoadingLabel.Text = message;
            LoadingOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        }

        // --- Recording Logic ---
        private void StartRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            StartRecording(false);
        }

        private void UpdateRecordingUI()
        {
            if (_isRecording)
            {
                StartRecordingButton.Visibility = Visibility.Collapsed;
                RecordingControlsPanel.Visibility = Visibility.Visible;
                if (SettingsButton != null) SettingsButton.IsEnabled = false;
                if (NotesButton != null) NotesButton.IsEnabled = false;
                if (BackButton != null) BackButton.IsEnabled = false;
            }
            else
            {
                StartRecordingButton.Visibility = Visibility.Visible;
                RecordingControlsPanel.Visibility = Visibility.Collapsed;
                if (SettingsButton != null) SettingsButton.IsEnabled = true;
                if (NotesButton != null) NotesButton.IsEnabled = true;
                if (BackButton != null) BackButton.IsEnabled = true;
            }
        }

        private void StartRecording(bool isAppendMode = false)
        {
            if (_isRecording) return;
            _maxDurationReached = false;

            if (!isAppendMode)
            {
                _sessionDurationSeconds = 0;
                _sessionCostUsd = 0;
                if (SegmentStatsLabel != null)
                {
                    SegmentStatsLabel.Text = "";
                }
            }

            // API Key Validation before recording
            string apiKey = Properties.Settings.Default.ApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                CustomMessageBox.Show("API Key belum diisi! Silakan isi terlebih dahulu di menu Settings (ikon gerigi) sebelum memulai perekaman.", "API Key Kosong", false);
                SetAppState(AppState.Settings);
                return;
            }

            _isAppendMode = isAppendMode;
                if (_isAppendMode)
                {
                    AppendTimerLabel.Text = _recordingDuration.ToString(@"mm\:ss\.f");
                }
            _tempWavFile = Path.Combine(Path.GetTempPath(), $"qt_temp_{Guid.NewGuid():N}.wav");

            try
            {
                _waveIn = new WaveInEvent();
                _waveIn.BufferMilliseconds = 25; // Low latency buffer (40 updates/sec)
                _waveIn.WaveFormat = new WaveFormat(16000, 16, 1); // 16kHz Mono 16-bit
                _waveIn.DataAvailable += WaveIn_DataAvailable;
                _waveIn.RecordingStopped += WaveIn_RecordingStopped;

                _waveWriter = new WaveFileWriter(_tempWavFile, _waveIn.WaveFormat);

                _isRecording = true;
                _shouldTranscribe = false;
                _recordingDuration = TimeSpan.Zero;
                
                ResetVisualizer();

                _recordingTimer?.Start();
                CompositionTarget.Rendering += CompositionTarget_Rendering;

                _waveIn.StartRecording();

                if (_isAppendMode)
                {
                    AppendMicButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(50, 10, 10)); // Dark red indication
                    AppendMicButton.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 30, 30));
                    AppendMicButton.BorderThickness = new Thickness(1);
                    // Swap mic icon to checkmark (white)
                    AppendMicButton.Content = new System.Windows.Shapes.Path
                    {
                        Data = System.Windows.Media.Geometry.Parse("M9,16.17L4.83,12l-1.42,1.41L9,19 21,7l-1.41-1.41z"),
                        Fill = System.Windows.Media.Brushes.White,
                        Stretch = Stretch.Uniform,
                        Width = 14,
                        Height = 14
                    };
                    // Hide stats, show pause/cancel controls
                    AppendStatsPanel.Visibility = Visibility.Collapsed;
                    AppendRecordingControls.Visibility = Visibility.Visible;
                    StatusLabel.Text = "00:00.0"; // Start segment stopwatch at zero
                    // Disable title bar buttons during append recording
                    if (SettingsButton != null) SettingsButton.IsEnabled = false;
                    if (BackButton != null) BackButton.IsEnabled = false;
                }
                else
                {
                    SetAppState(AppState.Recording);
                    UpdateRecordingUI();
                }
            }
            catch (Exception ex)
            {
                CustomMessageBox.Show($"Failed to access microphone: {ex.Message}", "Recording Error");
                StopRecording(false);
            }
        }

        private void StopRecording(bool shouldTranscribe)
        {
            if (!_isRecording) return;

            _shouldTranscribe = shouldTranscribe;
            _isRecording = false;

            // If paused, mic is already stopped; just reset pause state
            if (_isPaused)
            {
                _isPaused = false;
                // Writer is still open — WaveIn_RecordingStopped won't be called,
                // so we must flush/dispose the writer ourselves before transcribing
                _waveWriter?.Dispose();
                _waveWriter = null;
                ResetVisualizer();

                if (_isAppendMode)
                {
                    if (shouldTranscribe && !string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                    {
                        string filePath = _tempWavFile;
                        bool isAppend = _isAppendMode;
                        Dispatcher.BeginInvoke(new Action(async () => await ProcessTranscriptionAsync(filePath, isAppend)));
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                            try { File.Delete(_tempWavFile); } catch { }
                        ResetAppendButtonState();
                        StatusLabel.Text = "";
                    }
                }
                else
                {
                    ResetPauseButton();
                    if (shouldTranscribe && !string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                    {
                        string filePath = _tempWavFile;
                        bool isAppend = _isAppendMode;
                        Dispatcher.BeginInvoke(new Action(async () => await ProcessTranscriptionAsync(filePath, isAppend)));
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                            try { File.Delete(_tempWavFile); } catch { }
                        TimerTextBlock.Text = "00:00.0";
                        UpdateRecordingUI();
                    }
                }
                return;
            }

            _recordingTimer?.Stop();
            CompositionTarget.Rendering -= CompositionTarget_Rendering;

            try
            {
                _waveIn?.StopRecording();
            }
            catch
            {
                // Ignore failure to stop
            }

            if (!_isAppendMode)
            {
                UpdateRecordingUI();
            }
        }

        private void ResetPauseButton()
        {
            if (PauseRecordingButton == null) return;
            var canvas = new Canvas { Width = 16, Height = 16 };
            var bar1 = new System.Windows.Shapes.Rectangle { Width = 4, Height = 14, Fill = System.Windows.Media.Brushes.White, RadiusX = 1, RadiusY = 1 };
            var bar2 = new System.Windows.Shapes.Rectangle { Width = 4, Height = 14, Fill = System.Windows.Media.Brushes.White, RadiusX = 1, RadiusY = 1 };
            Canvas.SetLeft(bar1, 2); Canvas.SetTop(bar1, 1);
            Canvas.SetLeft(bar2, 10); Canvas.SetTop(bar2, 1);
            canvas.Children.Add(bar1);
            canvas.Children.Add(bar2);
            PauseRecordingButton.Content = canvas;
            PauseRecordingButton.ToolTip = "Pause";
        }

        private void WaveIn_DataAvailable(object? sender, WaveInEventArgs e)
        {
            _waveWriter?.Write(e.Buffer, 0, e.BytesRecorded);

            // Compute instant absolute PEAK amplitude
            float peak = 0;
            for (int i = 0; i < e.BytesRecorded; i += 2)
            {
                short sample = (short)((e.Buffer[i + 1] << 8) | e.Buffer[i]);
                float sample32 = Math.Abs(sample / 32768f);
                if (sample32 > peak)
                {
                    peak = sample32;
                }
            }
            UpdateVisualizerHeights(peak);
        }

        private void WaveIn_RecordingStopped(object? sender, StoppedEventArgs e)
        {
            // If we're pausing, just dispose the WaveIn device but keep the writer open
            // so audio can be appended when recording resumes
            if (_isPaused)
            {
                _waveIn?.Dispose();
                _waveIn = null;
                ResetVisualizer();
                return;
            }

            _waveWriter?.Dispose();
            _waveWriter = null;
            _waveIn?.Dispose();
            _waveIn = null;

            if (_maxDurationReached)
            {
                // Do NOT reset visualizer or delete file yet, wait for user choice
                return;
            }

            ResetVisualizer();

            if (_shouldTranscribe && !string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
            {
                string filePath = _tempWavFile;
                bool isAppend = _isAppendMode;
                Dispatcher.BeginInvoke(new Action(async () => await ProcessTranscriptionAsync(filePath, isAppend)));
            }
            else
            {
                // Delete unused wav file
                if (!string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                {
                    try { File.Delete(_tempWavFile); } catch { }
                }

                if (_isAppendMode)
                {
                    ResetAppendButtonState();
                    StatusLabel.Text = "";
                }
                else
                {
                    // Stay on recording page but show timer as reset
                    TimerTextBlock.Text = "00:00.0";
                    UpdateRecordingUI();
                }
            }
        }

        private void RecordingTimer_Tick(object? sender, EventArgs e)
        {
            _recordingDuration = _recordingDuration.Add(TimeSpan.FromMilliseconds(100));

            double maxSec = Properties.Settings.Default.MaxDuration;
            if (maxSec <= 0) maxSec = 600;

            if (_recordingDuration.TotalSeconds >= maxSec)
            {
                _recordingDuration = TimeSpan.FromSeconds(maxSec);
                if (_isAppendMode)
                {
                    AppendTimerLabel.Text = _recordingDuration.ToString(@"mm\:ss\.f");
                }
                else
                {
                    TimerTextBlock.Text = _recordingDuration.ToString(@"mm\:ss\.f");
                }

                // Stop active capture but DO NOT transcribe automatically
                _maxDurationReached = true;
                _isRecording = false;

                _recordingTimer?.Stop();
                CompositionTarget.Rendering -= CompositionTarget_Rendering;
                _waveIn?.StopRecording(); // Stop capture asynchronously

                // Display warning custom message box, user must manually decide (done/cancel)
                CustomMessageBox.Show($"Batas durasi rekaman ({maxSec / 60:F0} menit) telah tercapai. Perekaman dihentikan.\n\nKlik centang (checkmark) untuk men-transcribe rekaman yang ada, atau klik X untuk membatalkan.", "Durasi Maksimal Tercapai", false);
            }
            else
            {
                if (_isAppendMode)
                {
                    AppendTimerLabel.Text = _recordingDuration.ToString(@"mm\:ss\.f");
                }
                else
                {
                    TimerTextBlock.Text = _recordingDuration.ToString(@"mm\:ss\.f");
                }
            }
        }

        // --- Visualizer Bar Render ---
        private void UpdateVisualizerHeights(float peak)
        {
            // Scale peak value (voice peak amplitude is typically 0.1 to 0.7)
            double val = peak * 110.0;
            if (val > 60.0) val = 60.0;
            if (val < 4.0) val = 4.0;

            for (int i = 0; i < 16; i++)
            {
                double factor = 1.0;
                // Symmetrical bell-curve wave shape (peak at index 7, 8)
                int distFromCenter = Math.Abs(i - 8);
                if (distFromCenter <= 1) factor = 1.3;
                else if (distFromCenter <= 3) factor = 1.0;
                else if (distFromCenter <= 5) factor = 0.7;
                else factor = 0.3;

                double target = val * factor + _rand.NextDouble() * 4.0 - 2.0;
                if (target < 4) target = 4;
                if (target > 60) target = 60;

                _targetHeights[i] = target;
            }
        }

        private void CompositionTarget_Rendering(object? sender, EventArgs e)
        {
            UpdateBarPhysics(Bar0, 0);
            UpdateBarPhysics(Bar1, 1);
            UpdateBarPhysics(Bar2, 2);
            UpdateBarPhysics(Bar3, 3);
            UpdateBarPhysics(Bar4, 4);
            UpdateBarPhysics(Bar5, 5);
            UpdateBarPhysics(Bar6, 6);
            UpdateBarPhysics(Bar7, 7);
            UpdateBarPhysics(Bar8, 8);
            UpdateBarPhysics(Bar9, 9);
            UpdateBarPhysics(Bar10, 10);
            UpdateBarPhysics(Bar11, 11);
            UpdateBarPhysics(Bar12, 12);
            UpdateBarPhysics(Bar13, 13);
            UpdateBarPhysics(Bar14, 14);
            UpdateBarPhysics(Bar15, 15);
        }

        private void UpdateBarPhysics(System.Windows.Shapes.Rectangle bar, int index)
        {
            if (bar == null) return;
            
            double current = bar.Height;
            if (double.IsNaN(current)) current = 4;
            
            double target = _targetHeights[index];
            double next;
            
            if (target > current)
            {
                // Snappy, instant rise to peak amplitude
                next = current + (target - current) * 0.45;
            }
            else
            {
                // Smooth gravitational slide down
                next = current - 1.8;
                if (next < target) next = target;
            }
            
            if (next < 4) next = 4;
            if (next > 60) next = 60;
            
            bar.Height = next;
        }

        private void ResetVisualizer()
        {
            for (int i = 0; i < 16; i++)
            {
                _targetHeights[i] = 4;
            }

            if (Bar0 != null) Bar0.Height = 4;
            if (Bar1 != null) Bar1.Height = 4;
            if (Bar2 != null) Bar2.Height = 4;
            if (Bar3 != null) Bar3.Height = 4;
            if (Bar4 != null) Bar4.Height = 4;
            if (Bar5 != null) Bar5.Height = 4;
            if (Bar6 != null) Bar6.Height = 4;
            if (Bar7 != null) Bar7.Height = 4;
            if (Bar8 != null) Bar8.Height = 4;
            if (Bar9 != null) Bar9.Height = 4;
            if (Bar10 != null) Bar10.Height = 4;
            if (Bar11 != null) Bar11.Height = 4;
            if (Bar12 != null) Bar12.Height = 4;
            if (Bar13 != null) Bar13.Height = 4;
            if (Bar14 != null) Bar14.Height = 4;
            if (Bar15 != null) Bar15.Height = 4;
        }

        private void ResetAppendButtonState()
        {
            AppendMicButton.Background = System.Windows.Media.Brushes.Transparent;
            AppendMicButton.BorderBrush = null;
            AppendMicButton.BorderThickness = new Thickness(0);
            // Restore mic icon
            var viewbox = new Viewbox { Width = 14, Height = 14, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center };
            var canvas = new Canvas { Width = 24, Height = 24 };
            var p1 = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse("M12,19 v3"), Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 2 };
            var p2 = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse("M19,10 v2 a7,7 0 0 1 -14,0 v-2"), Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 2 };
            var rect = new System.Windows.Shapes.Rectangle { Width = 6, Height = 13, RadiusX = 3, RadiusY = 3, Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 2, Fill = System.Windows.Media.Brushes.Transparent };
            Canvas.SetLeft(rect, 9); Canvas.SetTop(rect, 2);
            canvas.Children.Add(p1);
            canvas.Children.Add(p2);
            canvas.Children.Add(rect);
            viewbox.Child = canvas;
            AppendMicButton.Content = viewbox;
            // Restore stats, hide recording controls
            AppendStatsPanel.Visibility = Visibility.Visible;
            AppendRecordingControls.Visibility = Visibility.Collapsed;
            // Reset pause button state
            ResetAppendPauseButton();
            TranscriptTextBox.IsReadOnly = false; // Restore editing capability
            // Re-enable title bar buttons
            if (SettingsButton != null) SettingsButton.IsEnabled = true;
            if (BackButton != null) BackButton.IsEnabled = true;
        }

        private void ResetAppendPauseButton()
        {
            if (AppendPauseButton == null) return;
            var c = new Canvas { Width = 12, Height = 12 };
            var b1 = new System.Windows.Shapes.Rectangle { Width = 3, Height = 10, Fill = System.Windows.Media.Brushes.White, RadiusX = 1, RadiusY = 1 };
            var b2 = new System.Windows.Shapes.Rectangle { Width = 3, Height = 10, Fill = System.Windows.Media.Brushes.White, RadiusX = 1, RadiusY = 1 };
            Canvas.SetLeft(b1, 1); Canvas.SetTop(b1, 1);
            Canvas.SetLeft(b2, 8); Canvas.SetTop(b2, 1);
            c.Children.Add(b1); c.Children.Add(b2);
            AppendPauseButton.Content = c;
            AppendPauseButton.ToolTip = "Pause";
        }

        // --- Recording View Buttons ---
        private void CancelRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            if (_maxDurationReached)
            {
                _maxDurationReached = false;
                if (!string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                {
                    try { File.Delete(_tempWavFile); } catch { }
                }
                ResetVisualizer();
                if (_isAppendMode)
                {
                    ResetAppendButtonState();
                    StatusLabel.Text = "";
                }
                else
                {
                    TimerTextBlock.Text = "00:00.0";
                    UpdateRecordingUI();
                }
                return;
            }
            StopRecording(false);
        }

        private void PauseRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isPaused)
            {
                // Pause: stop mic + timer, keep writer open
                _isPaused = true;
                _recordingTimer?.Stop();
                CompositionTarget.Rendering -= CompositionTarget_Rendering;
                try { _waveIn?.StopRecording(); } catch { }

                // Swap icon to Play (resume)
                PauseRecordingButton.Content = new System.Windows.Shapes.Path
                {
                    Data = System.Windows.Media.Geometry.Parse("M8,5v14l11-7z"),
                    Fill = System.Windows.Media.Brushes.White,
                    Stretch = Stretch.Uniform,
                    Width = 16,
                    Height = 16
                };
                PauseRecordingButton.ToolTip = "Resume";
            }
            else
            {
                // Resume: create new WaveIn and append to same file/writer
                _isPaused = false;
                try
                {
                    _waveIn = new WaveInEvent();
                    _waveIn.BufferMilliseconds = 25;
                    _waveIn.WaveFormat = new WaveFormat(16000, 16, 1);
                    _waveIn.DataAvailable += WaveIn_DataAvailable;
                    _waveIn.RecordingStopped += WaveIn_RecordingStopped;
                    _waveIn.StartRecording();

                    _recordingTimer?.Start();
                    CompositionTarget.Rendering += CompositionTarget_Rendering;
                }
                catch (Exception ex)
                {
                    CustomMessageBox.Show($"Failed to resume recording: {ex.Message}", "Recording Error");
                    StopRecording(false);
                    return;
                }

                // Swap icon back to Pause
                var canvas = new Canvas { Width = 16, Height = 16 };
                var bar1 = new System.Windows.Shapes.Rectangle { Width = 4, Height = 14, Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xCC, 0x00)), RadiusX = 1, RadiusY = 1 };
                var bar2 = new System.Windows.Shapes.Rectangle { Width = 4, Height = 14, Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xCC, 0x00)), RadiusX = 1, RadiusY = 1 };
                Canvas.SetLeft(bar1, 2); Canvas.SetTop(bar1, 1);
                Canvas.SetLeft(bar2, 10); Canvas.SetTop(bar2, 1);
                canvas.Children.Add(bar1);
                canvas.Children.Add(bar2);
                PauseRecordingButton.Content = canvas;
                PauseRecordingButton.ToolTip = "Pause";
            }
        }

        private async void FinishRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            if (_maxDurationReached)
            {
                _maxDurationReached = false;
                ResetVisualizer();
                if (!string.IsNullOrEmpty(_tempWavFile) && File.Exists(_tempWavFile))
                {
                    string filePath = _tempWavFile;
                    bool isAppend = _isAppendMode;
                    await ProcessTranscriptionAsync(filePath, isAppend);
                }
                return;
            }
            StopRecording(true);
        }

        // --- Whisper API Calling ---
        private async Task ProcessTranscriptionAsync(string wavFilePath, bool isAppendMode)
        {
            SetLoading(true, isAppendMode ? "Transcribing segment..." : "Transcribing...");

            try
            {
                // Last-layer safety check: Read actual WAV duration to prevent credit draining
                double durationSeconds = 0;
                try
                {
                    using (var reader = new WaveFileReader(wavFilePath))
                    {
                        durationSeconds = reader.TotalTime.TotalSeconds;
                    }
                }
                catch (Exception ex)
                {
                    throw new Exception($"Gagal memvalidasi durasi audio: {ex.Message}");
                }

                double maxAllowed = Properties.Settings.Default.MaxDuration;
                if (maxAllowed <= 0) maxAllowed = 60;

                // Block if it strictly exceeds by more than 1s tolerance (for buffer/write delays)
                if (durationSeconds > (maxAllowed + 1.0))
                {
                    throw new Exception($"Durasi rekaman audio ({durationSeconds:F1} detik) melebihi batas maksimal ({maxAllowed} detik). Pengiriman dibatalkan demi keamanan kredit API Anda.");
                }

                string text = await TranscribeAudioAsync(wavFilePath);

                // Accumulate statistics on successful transcription
                double costPerHour = Properties.Settings.Default.ApiCostPerHour;
                if (costPerHour <= 0) costPerHour = 0.04;
                double cost = (durationSeconds / 3600.0) * costPerHour;

                Properties.Settings.Default.TotalDurationSeconds += durationSeconds;
                Properties.Settings.Default.TotalCostUsd += cost;
                Properties.Settings.Default.Save();

                // Accumulate session statistics
                _sessionDurationSeconds += durationSeconds;
                _sessionCostUsd += cost;

                // Format session cost
                string currency = Properties.Settings.Default.DisplayCurrency;
                if (string.IsNullOrWhiteSpace(currency)) currency = "IDR";
                currency = currency.Trim().ToUpper();

                double rate = 1.0;
                if (!_exchangeRates.TryGetValue(currency, out double parsedRate))
                {
                    rate = 1.0;
                    currency = "USD";
                }
                double convertedSessionCost = _sessionCostUsd * rate;
                string formattedSessionCost = FormatCost(convertedSessionCost, currency);
                
                if (isAppendMode)
                {
                    Dispatcher.Invoke(() =>
                    {
                        int caretIndex = TranscriptTextBox.CaretIndex;
                        string originalText = TranscriptTextBox.Text;
                        
                        // Add context spaces if cursor isn't isolated
                        string spacePrefix = (caretIndex > 0 && !originalText[caretIndex - 1].ToString().Equals(" ") && !originalText[caretIndex - 1].ToString().Equals("\n")) ? " " : "";
                        string spaceSuffix = (caretIndex < originalText.Length && !originalText[caretIndex].ToString().Equals(" ") && !originalText[caretIndex].ToString().Equals("\n")) ? " " : "";
                        
                        string insertText = spacePrefix + text.Trim() + spaceSuffix;
                        TranscriptTextBox.Text = originalText.Insert(caretIndex, insertText);
                        TranscriptTextBox.CaretIndex = caretIndex + insertText.Length;
                        TranscriptTextBox.Focus();
                        
                        ResetAppendButtonState();
                        StatusLabel.Text = "";
                        UpdateStatsDisplay();

                        int wordCount = CountWords(TranscriptTextBox.Text);
                        SegmentStatsLabel.Text = $"{_sessionDurationSeconds:F1}s • {wordCount} words • {formattedSessionCost}";
                    });
                }
                else
                {
                    Dispatcher.Invoke(() =>
                    {
                        TranscriptTextBox.Text = text.Trim();
                        UpdateRecordingUI(); // Re-enable title bar buttons before switching state
                        SetAppState(AppState.EditTranscript);
                        StatusLabel.Text = "";
                        UpdateStatsDisplay();

                        int wordCount = CountWords(TranscriptTextBox.Text);
                        SegmentStatsLabel.Text = $"{_sessionDurationSeconds:F1}s • {wordCount} words • {formattedSessionCost}";
                    });
                }
            }
            catch (Exception ex)
            {
                CustomMessageBox.Show($"Transcription failed: {ex.Message}", "API Error");
                if (isAppendMode)
                {
                    ResetAppendButtonState();
                    StatusLabel.Text = "";
                }
                else
                {
                    SetAppState(AppState.Recording);
                }
            }
            finally
            {
                SetLoading(false);
                
                // Cleanup wav file
                try
                {
                    if (File.Exists(wavFilePath))
                    {
                        File.Delete(wavFilePath);
                    }
                }
                catch { }

                MinimizeMemory();
            }
        }

        private async Task<string> TranscribeAudioAsync(string filePath)
        {
            string apiUrl = Properties.Settings.Default.ApiUrl;
            string apiKey = Properties.Settings.Default.ApiKey;

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new Exception("API Key is missing! Please configure it in Settings (Gear Icon).");
            }

            string endpoint = apiUrl.Trim();
            // Build the Whisper speech-to-text path from base URL
            if (!endpoint.EndsWith("/audio/transcriptions"))
            {
                if (endpoint.EndsWith("/"))
                {
                    endpoint += "audio/transcriptions";
                }
                else
                {
                    endpoint += "/audio/transcriptions";
                }
            }

            using (var form = new MultipartFormDataContent())
            {
                var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read);
                var fileContent = new StreamContent(fileStream);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
                {
                    Name = "\"file\"",
                    FileName = "\"audio.wav\""
                };
                form.Add(fileContent);

                string modelName = Properties.Settings.Default.ModelName;
                if (string.IsNullOrWhiteSpace(modelName))
                {
                    modelName = "whisper-large-v3-turbo";
                }
                var modelContent = new StringContent(modelName);
                modelContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
                {
                    Name = "\"model\""
                };
                form.Add(modelContent);

                using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    request.Content = form;

                    var response = await _httpClient.SendAsync(request, cts.Token);
                    var responseBody = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new Exception($"API Error ({response.StatusCode}): {responseBody}");
                    }

                    using (var jsonDoc = JsonDocument.Parse(responseBody))
                    {
                        if (jsonDoc.RootElement.TryGetProperty("text", out var textProp))
                        {
                            return textProp.GetString() ?? "";
                        }
                        else
                        {
                            return responseBody;
                        }
                    }
                }
            }
        }

        // --- Transcription View Buttons & Shortcuts ---
        private void AppendMicButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording)
            {
                // Clicking while recording stops it and appends
                StopRecording(true);
            }
            else
            {
                // Clicking while idle starts recording in append mode
                StartRecording(true);
            }
        }

        private void AppendPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isPaused)
            {
                _isPaused = true;
                _recordingTimer?.Stop();
                CompositionTarget.Rendering -= CompositionTarget_Rendering;
                try { _waveIn?.StopRecording(); } catch { }

                // Swap to resume (play) icon - white
                AppendPauseButton.Content = new System.Windows.Shapes.Path
                {
                    Data = System.Windows.Media.Geometry.Parse("M8,5v14l11-7z"),
                    Fill = System.Windows.Media.Brushes.White,
                    Stretch = Stretch.Uniform,
                    Width = 12,
                    Height = 12
                };
                AppendPauseButton.ToolTip = "Resume";
            }
            else
            {
                _isPaused = false;
                try
                {
                    _waveIn = new WaveInEvent();
                    _waveIn.BufferMilliseconds = 25;
                    _waveIn.WaveFormat = new WaveFormat(16000, 16, 1);
                    _waveIn.DataAvailable += WaveIn_DataAvailable;
                    _waveIn.RecordingStopped += WaveIn_RecordingStopped;
                    _waveIn.StartRecording();
                    _recordingTimer?.Start();
                    CompositionTarget.Rendering += CompositionTarget_Rendering;
                }
                catch (Exception ex)
                {
                    CustomMessageBox.Show($"Failed to resume recording: {ex.Message}", "Recording Error");
                    StopRecording(false);
                    return;
                }

                ResetAppendPauseButton();
            }
        }

        private void AppendCancelButton_Click(object sender, RoutedEventArgs e)
        {
            StopRecording(false);
        }

        private void NewRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            // Clear current transcript and restart recording
            TranscriptTextBox.Clear();
            SetAppState(AppState.Recording);
            StartRecording(false);
        }

        private void TranscriptTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // Intercept Ctrl+F inside the text editor
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.F)
            {
                ShowSearchPanel();
                e.Handled = true;
            }
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // Handle global keys in specific panels
            if (_currentState == AppState.Recording)
            {
                if (e.Key == Key.Enter)
                {
                    StopRecording(true);
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    StopRecording(false);
                    e.Handled = true;
                }
            }
        }

        // --- Search Functionality (Ctrl+F) ---
        private void ShowSearchPanel()
        {
            SearchBorder.Visibility = Visibility.Visible;
            SearchTermTextBox.Focus();
            SearchTermTextBox.SelectAll();
        }

        private void HideSearchPanel()
        {
            SearchBorder.Visibility = Visibility.Collapsed;
            TranscriptTextBox.Focus();
        }

        private void CloseSearchButton_Click(object sender, RoutedEventArgs e)
        {
            HideSearchPanel();
        }

        private void FindNextButton_Click(object sender, RoutedEventArgs e)
        {
            PerformSearch();
        }

        private void SearchTermTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                PerformSearch();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                HideSearchPanel();
                e.Handled = true;
            }
        }

        private string _lastSearchTerm = "";

        private void PerformSearch()
        {
            string term = SearchTermTextBox.Text;
            if (string.IsNullOrEmpty(term)) return;

            string text = TranscriptTextBox.Text;
            int startIndex = 0;

            // Reset search offset if search term changed
            if (term != _lastSearchTerm)
            {
                _lastSearchTerm = term;
                startIndex = 0;
            }
            else
            {
                // Start from the current caret or after selection
                startIndex = TranscriptTextBox.SelectionStart + TranscriptTextBox.SelectionLength;
                if (startIndex >= text.Length)
                {
                    startIndex = 0; // Wrap around to the top
                }
            }

            int foundIndex = text.IndexOf(term, startIndex, StringComparison.OrdinalIgnoreCase);
            
            // If not found in the rest, try wrapping around from top
            if (foundIndex == -1 && startIndex > 0)
            {
                foundIndex = text.IndexOf(term, 0, StringComparison.OrdinalIgnoreCase);
            }

            if (foundIndex != -1)
            {
                TranscriptTextBox.Focus();
                TranscriptTextBox.Select(foundIndex, term.Length);
                
                // Scroll the textbox viewport to display the selection
                var rect = TranscriptTextBox.GetRectFromCharacterIndex(foundIndex);
                if (rect != Rect.Empty)
                {
                    TranscriptTextBox.ScrollToVerticalOffset(rect.Top + TranscriptTextBox.VerticalOffset - 20);
                }
            }
            else
            {
                StatusLabel.Text = $"No match found for: \"{term}\"";
            }
        }

        // --- Settings Management ---
        private void NotesButton_Click(object sender, RoutedEventArgs e)
        {
            SetAppState(AppState.EditTranscript);
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording) return;
            SetAppState(AppState.Recording);
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording)
            {
                StopRecording(false);
            }
            SetAppState(AppState.Settings);
        }

        private void CloseSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            SetAppState(AppState.Recording);
        }

        private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(MaxDurationTextBox.Text.Trim(), out int maxDur) || maxDur <= 0)
            {
                CustomMessageBox.Show("Durasi maksimal harus berupa angka positif (detik)!", "Input Tidak Valid");
                return;
            }

            if (!double.TryParse(CostTextBox.Text.Trim(), out double costPerHour) || costPerHour < 0)
            {
                CustomMessageBox.Show("Harga API harus berupa angka desimal positif (USD/jam)!", "Input Tidak Valid");
                return;
            }

            string cur = CurrencyTextBox.Text.Trim().ToUpper();
            if (string.IsNullOrWhiteSpace(cur) || cur.Length != 3)
            {
                CustomMessageBox.Show("Kode mata uang display harus berupa 3 huruf (contoh: IDR, USD, EUR)!", "Input Tidak Valid");
                return;
            }

            Properties.Settings.Default.ApiUrl = UrlTextBox.Text.Trim();
            Properties.Settings.Default.ApiKey = KeyTextBox.Text.Trim();
            Properties.Settings.Default.ModelName = ModelTextBox.Text.Trim();
            Properties.Settings.Default.MaxDuration = maxDur;
            Properties.Settings.Default.ApiCostPerHour = costPerHour;
            Properties.Settings.Default.DisplayCurrency = cur;
            Properties.Settings.Default.LaunchOnStartup = LaunchOnStartupCheckBox.IsChecked == true;
            Properties.Settings.Default.Save();

            // Re-register hotkey if changed
            UnregisterGlobalHotkey();
            RegisterGlobalHotkey();

            // Update tray tooltip with new hotkey
            if (_notifyIcon != null)
            {
                _notifyIcon.Text = $"Quick Transcribe ({HotkeyToString()})";
            }

            // Apply startup setting
            SetLaunchOnStartup(Properties.Settings.Default.LaunchOnStartup);

            UpdateStatsDisplay();

            CustomMessageBox.Show("API Configuration saved successfully!", "Settings", false);
            SetAppState(AppState.Recording);
        }

        private void UpdateStatsDisplay()
        {
            double totalSeconds = Properties.Settings.Default.TotalDurationSeconds;
            double totalCostUsd = Properties.Settings.Default.TotalCostUsd;

            TotalDurationLabel.Text = FormatDuration(totalSeconds);

            string currency = Properties.Settings.Default.DisplayCurrency;
            if (string.IsNullOrWhiteSpace(currency))
            {
                currency = "IDR";
            }
            currency = currency.Trim().ToUpper();

            double rate = 1.0;
            if (_exchangeRates.TryGetValue(currency, out double parsedRate))
            {
                rate = parsedRate;
            }
            else
            {
                currency = "USD";
                rate = 1.0;
            }

            double convertedCost = totalCostUsd * rate;
            TotalCostLabel.Text = FormatCost(convertedCost, currency);
        }

        private string FormatDuration(double totalSeconds)
        {
            if (totalSeconds <= 0) return "0s";
            
            var t = TimeSpan.FromSeconds(totalSeconds);
            var parts = new List<string>();
            
            if (t.Hours > 0) parts.Add($"{t.Hours}h");
            if (t.Minutes > 0) parts.Add($"{t.Minutes}m");
            
            if (t.Hours == 0 && t.Minutes == 0)
            {
                parts.Add($"{totalSeconds:F1}s");
            }
            else if (t.Seconds > 0)
            {
                parts.Add($"{t.Seconds}s");
            }
            
            return string.Join(" ", parts);
        }

        private void LoadSettings()
        {
            UrlTextBox.Text = Properties.Settings.Default.ApiUrl;
            KeyTextBox.Text = Properties.Settings.Default.ApiKey;
            ModelTextBox.Text = Properties.Settings.Default.ModelName;
            MaxDurationTextBox.Text = Properties.Settings.Default.MaxDuration.ToString();
            CostTextBox.Text = Properties.Settings.Default.ApiCostPerHour.ToString("0.0000");
            CurrencyTextBox.Text = Properties.Settings.Default.DisplayCurrency;
            LaunchOnStartupCheckBox.IsChecked = Properties.Settings.Default.LaunchOnStartup;
            HotkeyCaptureText.Text = HotkeyToString();
        }

        private int CountWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            return text.Split(new[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        private string FormatCost(double amount, string currency)
        {
            if (amount <= 0)
            {
                return currency == "IDR" ? "Rp0,00" : (currency == "USD" ? "$0.00" : $"{currency} 0.00");
            }
            
            // Format up to 6 decimal places to capture micro-costs (like 1 second audio)
            string formattedVal = amount.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture);
            
            // Trim trailing zeros but keep at least 2 decimal places
            int dotIndex = formattedVal.IndexOf('.');
            if (dotIndex != -1)
            {
                int minLength = dotIndex + 3; // keeping e.g. "0.00"
                int i = formattedVal.Length - 1;
                while (i >= minLength && formattedVal[i] == '0')
                {
                    i--;
                }
                formattedVal = formattedVal.Substring(0, i + 1);
            }
            
            if (currency == "IDR")
            {
                return $"Rp{formattedVal.Replace(".", ",")}";
            }
            else if (currency == "USD")
            {
                return $"${formattedVal}";
            }
            else
            {
                return $"{currency} {formattedVal}";
            }
        }

        // --- Hotkey Capture & Helpers ---

        private bool _isCapturingHotkey = false;

        private void HotkeyCapture_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isCapturingHotkey) return;
            _isCapturingHotkey = true;

            HotkeyCaptureBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0xE6, 0x76));
            HotkeyCaptureText.Text = "Press keys...";
            HotkeyCaptureText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF));

            this.KeyDown += HotkeyCapture_KeyDown;
            this.KeyUp += HotkeyCapture_KeyUp;
        }

        private void HotkeyCapture_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            e.Handled = true;
        }

        private void HotkeyCapture_KeyUp(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!_isCapturingHotkey) return;

            Key key = (e.Key == Key.System) ? e.SystemKey : e.Key;
            uint modifiers = 0;

            if ((Keyboard.Modifiers & ModifierKeys.Control) > 0) modifiers |= 0x0002;
            if ((Keyboard.Modifiers & ModifierKeys.Alt) > 0) modifiers |= 0x0001;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) > 0) modifiers |= 0x0004;
            if ((Keyboard.Modifiers & ModifierKeys.Windows) > 0) modifiers |= 0x0008;

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);

            // Don't capture modifier-only presses
            if (key == Key.LeftCtrl || key == Key.RightCtrl ||
                key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift ||
                key == Key.LWin || key == Key.RWin)
            {
                return;
            }

            Properties.Settings.Default.HotkeyModifiers = (int)modifiers;
            Properties.Settings.Default.HotkeyKey = (int)vk;
            HotkeyCaptureText.Text = HotkeyToString();

            this.KeyDown -= HotkeyCapture_KeyDown;
            this.KeyUp -= HotkeyCapture_KeyUp;

            _isCapturingHotkey = false;
            HotkeyCaptureBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x33));
            HotkeyCaptureText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xAA, 0xAA, 0xAA));
        }

        private string HotkeyToString()
        {
            uint modifiers = (uint)Properties.Settings.Default.HotkeyModifiers;
            uint vk = (uint)Properties.Settings.Default.HotkeyKey;

            if (modifiers == 0 && vk == 0) return "Not set";

            var parts = new System.Text.StringBuilder();
            if ((modifiers & 0x0002) != 0) parts.Append("Ctrl + ");
            if ((modifiers & 0x0001) != 0) parts.Append("Alt + ");
            if ((modifiers & 0x0004) != 0) parts.Append("Shift + ");
            if ((modifiers & 0x0008) != 0) parts.Append("Win + ");

            if (vk >= 0x70 && vk <= 0x87)
            {
                parts.Append($"F{1 + vk - 0x70}");
            }
            else
            {
                Key key = KeyInterop.KeyFromVirtualKey((int)vk);
                parts.Append(key.ToString());
            }

            return parts.ToString();
        }

        private void LaunchOnStartup_Changed(object sender, RoutedEventArgs e)
        {
            // Handled in SaveSettingsButton_Click
        }

        private void SetLaunchOnStartup(bool enable)
        {
            string appPath = Environment.ProcessPath ?? "";
            string registryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            string valueName = "QuickTranscribe";

            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registryKey, true))
                {
                    if (enable)
                    {
                        string command = $"\"{appPath}\" --hidden";
                        key?.SetValue(valueName, command);
                    }
                    else
                    {
                        key?.DeleteValue(valueName, false);
                    }
                }
            }
            catch
            {
                // Silently fail — registry might not be writable
            }
        }
    }
}