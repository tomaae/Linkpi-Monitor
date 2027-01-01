using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Linkpi_Monitor;

public partial class WatchWindow : Window
{
    private static readonly Brush OnlineBrush = CreateBrush("#39D98A");
    private static readonly Brush WarningBrush = CreateBrush("#F5B82E");
    private static readonly Brush OfflineBrush = CreateBrush("#FF5C5C");
    private static readonly Brush AccentBrush = CreateBrush("#F5B82E");
    private static readonly Brush AccentTextBrush = CreateBrush("#1C1608");
    private static readonly TimeSpan SnapshotConfirmationDuration = TimeSpan.FromSeconds(2);

    private readonly string _channelName;
    private readonly Uri _streamUri;
    private readonly Size _minimumWindowSize;
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _mediaPlayer;
    private readonly DispatcherTimer _videoSizeTimer;
    private readonly DispatcherTimer _snapshotConfirmationTimer;
    private readonly CancellationTokenSource _snapshotCancellation = new();
    private Task _snapshotOperation = Task.CompletedTask;
    private Task? _shutdownTask;
    private bool _snapshotBusy;
    private bool _closeReady;
    private readonly VideoGeometry _channelVideoGeometry;
    private Media? _media;
    private volatile bool _hasVideoOutput;
    private volatile bool _isClosing;
    private bool _isMuted;
    private bool _canRestartPlayback;
    private VideoGeometry _videoGeometry;
    private Size _nativeVideoSize = Size.Empty;
    private nint _videoSurface;
    private double? _manualZoom;

    public WatchWindow(ChannelDisplay channel)
    {
        InitializeComponent();
        _minimumWindowSize = new Size(MinWidth, MinHeight);
        if (channel.WatchUri is null)
        {
            throw new ArgumentException("The selected channel does not advertise a watchable stream.", nameof(channel));
        }

        _channelName = channel.Name;
        _streamUri = channel.WatchUri;
        _channelVideoGeometry = VideoGeometry.FromChannel(channel);
        _videoGeometry = _channelVideoGeometry;
        Title = $"{channel.Name} — LinkPi Monitor";
        ChannelNameText.Text = channel.Name;
        StreamAddressText.Text = $"{_streamUri.Scheme.ToUpperInvariant()} stream · {_streamUri.Host}";

        Core.Initialize();
        _libVlc = new LibVLC("--no-video-title-show", "--rtsp-tcp", "--network-caching=300");
        _mediaPlayer = new VlcMediaPlayer(_libVlc) { Volume = 75 };
        VideoView.MediaPlayer = _mediaPlayer;
        _videoSizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _videoSizeTimer.Tick += (_, _) => RefreshNativeVideoSize();
        _snapshotConfirmationTimer = new DispatcherTimer { Interval = SnapshotConfirmationDuration };
        _snapshotConfirmationTimer.Tick += SnapshotConfirmationTimer_Tick;

        _mediaPlayer.Opening += (_, _) => SetPlaybackStatus("Opening stream", WarningBrush, canRestart: false);
        _mediaPlayer.Buffering += (_, args) => SetPlaybackStatus($"Buffering {args.Cache:0}%", WarningBrush, canRestart: false);
        _mediaPlayer.Playing += (_, _) => SetPlaybackStatus("Playing", OnlineBrush, canRestart: false);
        _mediaPlayer.Vout += (_, args) =>
        {
            _hasVideoOutput = args.Count > 0;
            ApplySnapshotButtonState();
            ApplyConfiguredAspectRatio();
            if (_hasVideoOutput)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshNativeVideoSize);
            }
        };
        _mediaPlayer.Paused += (_, _) => SetPlaybackStatus("Paused", WarningBrush);
        _mediaPlayer.Stopped += (_, _) => SetPlaybackStatus("Stopped", WarningBrush, canRestart: true);
        _mediaPlayer.EncounteredError += (_, _) => SetPlaybackStatus("Playback failed", OfflineBrush, canRestart: true);
        _mediaPlayer.EndReached += (_, _) => SetPlaybackStatus("Stream ended", WarningBrush, canRestart: true);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AttachScrollableVideoSurface();
        var dpi = VisualTreeHelper.GetDpi(this);
        FitWindowToVideo(new Size(VideoHost.ActualWidth * dpi.DpiScaleX, VideoHost.ActualHeight * dpi.DpiScaleY));
        StartPlayback();
        _videoSizeTimer.Start();
    }

    private void StartPlayback()
    {
        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.Stop();
        }
        _media?.Dispose();
        _media = new Media(_libVlc, _streamUri);
        _media.AddOption(":rtsp-tcp");
        _media.AddOption(":network-caching=300");
        _mediaPlayer.Play(_media);
        _mediaPlayer.Mute = _isMuted;
        ApplyConfiguredAspectRatio();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_canRestartPlayback)
        {
            _canRestartPlayback = false;
            ApplyPlaybackButtonState();
            SetPlaybackStatus("Opening stream", WarningBrush, canRestart: false);
            StartPlayback();
            return;
        }

        _isMuted = !_isMuted;
        _mediaPlayer.Mute = _isMuted;
        ApplyPlaybackButtonState();
    }

    private void ApplyPlaybackButtonState()
    {
        if (_canRestartPlayback)
        {
            MuteButton.Content = "Play";
            MuteButton.ToolTip = "Restart this live view";
        }
        else
        {
            MuteButton.Content = _isMuted ? "Unmute" : "Mute";
            MuteButton.ToolTip = _isMuted ? "Restore audio for this live view" : "Mute this live view";
        }

        if (_canRestartPlayback || _isMuted)
        {
            MuteButton.Background = AccentBrush;
            MuteButton.BorderBrush = AccentBrush;
            MuteButton.Foreground = AccentTextBrush;
        }
        else
        {
            MuteButton.ClearValue(BackgroundProperty);
            MuteButton.ClearValue(BorderBrushProperty);
            MuteButton.ClearValue(ForegroundProperty);
        }
    }

    private void VideoOverlay_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        NativeSizeMenuItem.IsEnabled = !_nativeVideoSize.IsEmpty;
        CopyImageMenuItem.IsEnabled = CanCaptureSnapshot();
        SaveImageMenuItem.IsEnabled = CopyImageMenuItem.IsEnabled;
    }

    private void NativeSizeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_nativeVideoSize.IsEmpty || _isClosing) return;

        _manualZoom = null;
        WindowState = WindowState.Normal;
        UpdateLayout();
        FitWindowToVideo(_nativeVideoSize);
    }

    private async void CopyImageMenuItem_Click(object sender, RoutedEventArgs e) => await StartSnapshotAsync(saveToFile: false);

    private async void SaveImageMenuItem_Click(object sender, RoutedEventArgs e) => await StartSnapshotAsync(saveToFile: true);

    private Task StartSnapshotAsync(bool saveToFile)
    {
        if (_snapshotBusy || _isClosing || !_hasVideoOutput) return Task.CompletedTask;
        _snapshotBusy = true;
        ApplySnapshotButtonState();
        return _snapshotOperation = ProcessSnapshotAsync(saveToFile);
    }

    private async Task ProcessSnapshotAsync(bool saveToFile)
    {
        try
        {
            var frame = await FrameSnapshot.CaptureAsync(CaptureSnapshot, _snapshotCancellation.Token);
            _snapshotCancellation.Token.ThrowIfCancellationRequested();
            if (saveToFile)
            {
                var filePath = ChooseSnapshotPath();
                if (filePath is null) return;
                await frame.SaveAsync(filePath, _snapshotCancellation.Token);
                if (!_isClosing) ShowSnapshotConfirmation("Frame saved");
            }
            else
            {
                Clipboard.SetDataObject(frame.CreateClipboardData(), copy: true);
                ShowSnapshotConfirmation("Frame copied");
            }
        }
        catch (OperationCanceledException) when (_snapshotCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_isClosing) ShowSnapshotError(saveToFile ? "The frame could not be saved." : "The frame could not be copied.", exception);
        }
        finally
        {
            _snapshotBusy = false;
            ApplySnapshotButtonState();
        }
    }

    private bool CaptureSnapshot(string path)
    {
        uint frameWidth = 0;
        uint frameHeight = 0;
        var (width, height) = _mediaPlayer.Size(0, ref frameWidth, ref frameHeight)
            ? _channelVideoGeometry.GetSnapshotSize(frameWidth, frameHeight)
            : (0u, 0u);
        return _mediaPlayer.TakeSnapshot(0, path, width, height);
    }

    private bool CanCaptureSnapshot() => _hasVideoOutput && !_isClosing && !_snapshotBusy;

    private void ApplySnapshotButtonState()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)ApplySnapshotButtonState);
            return;
        }

        var canCapture = CanCaptureSnapshot();
        CopyFrameButton.IsEnabled = canCapture;
        SaveFrameButton.IsEnabled = canCapture;
    }

    private string? ChooseSnapshotPath()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save video frame",
            FileName = SnapshotFileName.Create(_channelName, DateTime.Now),
            DefaultExt = ".png",
            Filter = "PNG image (*.png)|*.png",
            AddExtension = true,
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return null;
        }

        var filePath = SnapshotFileName.EnsurePngExtension(dialog.FileName);
        if (!filePath.Equals(dialog.FileName, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(filePath) &&
            MessageBox.Show(this, $"{Path.GetFileName(filePath)} already exists. Replace it?", "Confirm save",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return null;
        }
        return filePath;
    }

    private void ShowSnapshotConfirmation(string message)
    {
        SnapshotConfirmationText.Text = message;
        SnapshotConfirmation.Visibility = Visibility.Visible;
        _snapshotConfirmationTimer.Stop();
        _snapshotConfirmationTimer.Start();
    }

    private void SnapshotConfirmationTimer_Tick(object? sender, EventArgs e)
    {
        _snapshotConfirmationTimer.Stop();
        SnapshotConfirmation.Visibility = Visibility.Collapsed;
    }

    private void ShowSnapshotError(string message, Exception exception) =>
        MessageBox.Show(this, $"{message}\n\n{exception.Message}", "Snapshot failed",
            MessageBoxButton.OK, MessageBoxImage.Error);

    private void VideoHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateVideoZoom();

    private void Window_DpiChanged(object sender, DpiChangedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateVideoZoom);

    private void Video_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isClosing || _videoSurface == 0 || _nativeVideoSize.IsEmpty ||
            (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        e.Handled = true;
        var dpi = VisualTreeHelper.GetDpi(this);
        var current = VideoExtent.Width * dpi.DpiScaleX / _nativeVideoSize.Width;
        var zoom = Math.Clamp(current + 0.1 * e.Delta / Mouse.MouseWheelDeltaForOneLine, Math.Min(0.1, current), 1);
        if (Math.Abs(zoom - current) < 0.0001) return;

        // Keep the center of the visible frame in place while the scroll extent changes.
        var centerX = (VideoScroll.HorizontalOffset + VideoView.Width / 2) / VideoExtent.Width;
        var centerY = (VideoScroll.VerticalOffset + VideoView.Height / 2) / VideoExtent.Height;
        _manualZoom = zoom;
        UpdateVideoZoom();
        VideoScroll.UpdateLayout();
        VideoScroll.ScrollToHorizontalOffset(Math.Max(0, centerX * VideoExtent.Width - VideoView.Width / 2));
        VideoScroll.ScrollToVerticalOffset(Math.Max(0, centerY * VideoExtent.Height - VideoView.Height / 2));
    }

    private void VideoScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateVideoViewport();

    private void ApplyConfiguredAspectRatio()
    {
        if (!_isClosing && _channelVideoGeometry.VlcAspectRatio is { } aspectRatio)
        {
            _mediaPlayer.AspectRatio = aspectRatio;
        }
    }

    private void FitWindowToVideo(Size maximumVideoPixels)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var workArea = GetMonitorWorkArea(dpi);
        var chromeWidth = ActualWidth - VideoHost.ActualWidth;
        var chromeHeight = ActualHeight - VideoHost.ActualHeight;
        var maximumWidth = Math.Min(maximumVideoPixels.Width, (workArea.Width - chromeWidth) * dpi.DpiScaleX);
        var maximumHeight = Math.Min(maximumVideoPixels.Height, (workArea.Height - chromeHeight) * dpi.DpiScaleY);
        var (videoWidth, videoHeight) = _videoGeometry.FitWithin(maximumWidth, maximumHeight);
        MinWidth = Math.Min(_minimumWindowSize.Width, workArea.Width);
        MinHeight = Math.Min(_minimumWindowSize.Height, workArea.Height);
        var windowWidth = Math.Clamp(videoWidth / dpi.DpiScaleX + chromeWidth, MinWidth, workArea.Width);
        var windowHeight = Math.Clamp(videoHeight / dpi.DpiScaleY + chromeHeight, MinHeight, workArea.Height);

        var centeredLeft = Left + (ActualWidth - windowWidth) / 2;
        var centeredTop = Top + (ActualHeight - windowHeight) / 2;

        // Move inside the work area before growing, so the resize stays on this monitor.
        Left = Math.Clamp(centeredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - windowWidth));
        Top = Math.Clamp(centeredTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - windowHeight));
        Width = windowWidth;
        Height = windowHeight;
        UpdateLayout();
        UpdateVideoZoom();
    }

    private void UpdateVideoZoom()
    {
        if (_isClosing || VideoHost.ActualWidth <= 0 || VideoHost.ActualHeight <= 0 || _videoGeometry.AspectRatio <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var maximumWidth = Math.Floor(VideoHost.ActualWidth * dpi.DpiScaleX);
        var maximumHeight = Math.Floor(VideoHost.ActualHeight * dpi.DpiScaleY);
        if (!_nativeVideoSize.IsEmpty)
        {
            maximumWidth = Math.Min(maximumWidth, _nativeVideoSize.Width);
            maximumHeight = Math.Min(maximumHeight, _nativeVideoSize.Height);
        }

        var (width, height) = _manualZoom is double zoom
            ? (_nativeVideoSize.Width * zoom, _nativeVideoSize.Height * zoom)
            : _videoGeometry.FitWithin(maximumWidth, maximumHeight);
        VideoExtent.Width = width / dpi.DpiScaleX;
        VideoExtent.Height = height / dpi.DpiScaleY;
        var overflows = _manualZoom.HasValue &&
            (VideoExtent.Width > VideoHost.ActualWidth || VideoExtent.Height > VideoHost.ActualHeight);
        var scrollBars = overflows ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        VideoScroll.HorizontalScrollBarVisibility = scrollBars;
        VideoScroll.VerticalScrollBarVisibility = scrollBars;
        UpdateVideoViewport();

        if (!_nativeVideoSize.IsEmpty)
        {
            ZoomText.Text = $"Zoom {100 * width / _nativeVideoSize.Width:0.#}%";
            ZoomText.Visibility = Visibility.Visible;
        }
    }

    private void UpdateVideoViewport()
    {
        if (_isClosing || VideoScroll.ViewportWidth <= 0 || VideoScroll.ViewportHeight <= 0) return;

        var width = Math.Min(VideoExtent.Width, VideoScroll.ViewportWidth);
        var height = Math.Min(VideoExtent.Height, VideoScroll.ViewportHeight);
        VideoView.Width = width;
        VideoView.Height = height;
        VideoView.Margin = new Thickness(
            (VideoScroll.ViewportWidth - width) / 2,
            (VideoScroll.ViewportHeight - height) / 2, 0, 0);

        if (_videoSurface == 0) return;

        var dpi = VisualTreeHelper.GetDpi(VideoView);
        const uint noZOrderOrActivation = 0x0014;
        SetWindowPos(_videoSurface, 0,
            -(int)Math.Round(VideoScroll.HorizontalOffset * dpi.DpiScaleX),
            -(int)Math.Round(VideoScroll.VerticalOffset * dpi.DpiScaleY),
            Math.Max(1, (int)Math.Round(VideoExtent.Width * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Round(VideoExtent.Height * dpi.DpiScaleY)),
            noZOrderOrActivation);
    }

    private void AttachScrollableVideoSurface()
    {
        var viewport = _mediaPlayer.Hwnd;
        if (viewport == 0) return;

        // WPF clipping does not affect a hosted HWND. The native child can pan
        // behind the viewport, while the WPF overlay stays inside its bounds.
        const uint childVisibleClipChildren = 0x52000000;
        _videoSurface = CreateWindowEx(0, "static", "", childVisibleClipChildren, 0, 0, 1, 1, viewport, 0, 0, 0);
        if (_videoSurface != 0)
        {
            _mediaPlayer.Hwnd = _videoSurface;
        }
    }

    private void RefreshNativeVideoSize()
    {
        uint width = 0;
        uint height = 0;
        if (_isClosing || !_hasVideoOutput || !_mediaPlayer.Size(0, ref width, ref height) || width == 0 || height == 0)
        {
            return;
        }

        var (displayWidth, displayHeight) = _channelVideoGeometry.GetPlaybackSize(width, height);
        var size = new Size(displayWidth, displayHeight);
        if (size == _nativeVideoSize) return;

        var firstVideoSize = _nativeVideoSize.IsEmpty;
        _nativeVideoSize = size;
        if (!_channelVideoGeometry.IsKnown)
        {
            _videoGeometry = new VideoGeometry(displayWidth / displayHeight, true, null);
        }

        if (firstVideoSize && WindowState == WindowState.Normal)
        {
            FitWindowToVideo(size);
        }
        else
        {
            UpdateVideoZoom();
        }
    }

    private Rect GetMonitorWorkArea(DpiScale dpi)
    {
        const uint monitorDefaultToNearest = 2;
        var monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, monitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return SystemParameters.WorkArea;

        return new Rect(
            info.WorkArea.Left / dpi.DpiScaleX,
            info.WorkArea.Top / dpi.DpiScaleY,
            (info.WorkArea.Right - info.WorkArea.Left) / dpi.DpiScaleX,
            (info.WorkArea.Bottom - info.WorkArea.Top) / dpi.DpiScaleY);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private void SetPlaybackStatus(string text, Brush brush, bool? canRestart = null)
    {
        if (_isClosing)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing)
            {
                return;
            }

            PlaybackStatusText.Text = text;
            PlaybackStatusDot.Fill = brush;
            if (canRestart.HasValue)
            {
                _canRestartPlayback = canRestart.Value;
                ApplyPlaybackButtonState();
            }
        });
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeReady) return;
        e.Cancel = true;
        await PrepareToCloseAsync();
        _ = Dispatcher.BeginInvoke(Close);
    }

    internal Task PrepareToCloseAsync() => _shutdownTask ??= ShutdownAsync();

    private async Task ShutdownAsync()
    {
        _isClosing = true;
        IsEnabled = false;
        _videoSizeTimer.Stop();
        _snapshotConfirmationTimer.Stop();
        _snapshotCancellation.Cancel();
        await _snapshotOperation;
        VideoView.MediaPlayer = null;
        await Task.Run(() =>
        {
            _mediaPlayer.Stop();
            _media?.Dispose();
            _mediaPlayer.Dispose();
            _libVlc.Dispose();
        });
        VideoView.Dispose();
        _snapshotCancellation.Dispose();
        _closeReady = true;
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        var owner = Owner;
        if (owner is null || !owner.IsVisible)
        {
            return;
        }

        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (owner.IsVisible)
            {
                owner.Activate();
                owner.Focus();
            }
        });
    }

    private static Brush CreateBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
