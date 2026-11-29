using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices;

namespace AutoBrightnessApp.Services.Camera;

public record CameraResolutionOption(int Width, int Height)
{
    public int PixelCount => Width * Height;
    public double AspectRatio => Height > 0 ? (double)Width / Height : 0.0;

    public string AspectRatioLabel
    {
        get
        {
            if (Width <= 0 || Height <= 0) return "";
            int gcd = Gcd(Width, Height);
            int rw = Width / gcd;
            int rh = Height / gcd;
            if (rw == 8 && rh == 5) { rw = 16; rh = 10; }
            return $"{rw}:{rh}";
        }
    }

    public override string ToString() => $"{Width} x {Height} ({AspectRatioLabel})";

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            int t = b;
            b = a % b;
            a = t;
        }
        return a;
    }
}

public record CameraDeviceItem(
    string Id,
    string GroupId,
    string SourceId,
    string DisplayName,
    IReadOnlyList<CameraResolutionOption> SupportedResolutions,
    CameraResolutionOption? DefaultResolution
)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Media Foundation の MFSampleExtension_CaptureMetadata 等から取得したフレーム単位のハードウェア露出メタデータ
/// </summary>
public record CaptureFrameMetadata(
    double? ExposureTimeSeconds,
    double? IsoSpeed,
    float? AnalogGain,
    float? DigitalGain,
    uint? WhiteBalanceKelvin,
    uint NominalRange // 0=Unknown, 1=Full(0..255), 2=Limited(16..235)
)
{
    public double? ExposureTimeMs => ExposureTimeSeconds is double s ? s * 1000.0 : null;

    public double? EffectiveIso
    {
        get
        {
            if (IsoSpeed is >= 10.0 and <= 500000.0)
            {
                return IsoSpeed;
            }
            if (AnalogGain is > 0.05f and <= 5000.0f)
            {
                double dg = DigitalGain is > 0.05f and <= 100.0f ? DigitalGain.Value : 1.0;
                return AnalogGain.Value * dg * 100.0;
            }
            return null;
        }
    }
}

public record FrameVisualMetrics(
    double MedianY,
    double P25Y,
    double P75Y,
    double P90Y,
    double LinearBaseLuma,
    double DarkRatio,
    double BrightRatio,
    double ClippedRatio,
    double PureNoise,
    double NormalizedNoise,
    double HistogramGapRatio,
    double DarkDampingFactor,
    double HighLightMultiplier,
    double NormalizedScore,
    string EstimationMode,
    double? ExposureTimeMs,
    double? IsoSpeed,
    double? Ev100,
    uint NominalRange
);

public record IlluminanceMeasurement(
    double NormalizedScore,
    double RawMedianY,
    double LinearBaseLuma,
    double DarkDampingFactor,
    double HighLightMultiplier,
    double NoiseLevel,
    double NormalizedNoise,
    double DarkRatio,
    double BrightRatio,
    double ClippedRatio,
    string AppliedPowerlineFrequency,
    int Width,
    int Height,
    string CameraName,
    string? SavedImageFileName,
    string EstimationMode = "Image",
    double? ExposureTimeMs = null,
    double? IsoSpeed = null,
    double? Ev100 = null,
    uint NominalRange = 0
);

public sealed class ContinuousCameraSession : IAsyncDisposable
{
    private readonly CameraDeviceItem _camera;
    private readonly CameraResolutionOption? _targetResolution;
    private readonly string _powerlineMode;
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private SoftwareBitmap? _latestBitmapClone;
    private IlluminanceMeasurement? _latestMeasurement;
    private DateTime _lastFrameTime = DateTime.MinValue;
    private string _appliedPowerlineStatus = "Unsupported";
    private uint _activeNominalRange;
    private int _activeWidth;
    private int _activeHeight;
    private int _warmupFrames;
    private volatile bool _isRunning;
    private volatile bool _isPreempted;
    private int _isProcessingFrame;

    public string CameraId => _camera.Id;
    public CameraResolutionOption? TargetResolution => _targetResolution;
    public string PowerlineMode => _powerlineMode;
    public bool IsRunning => _isRunning;
    public bool IsPreempted => _isPreempted;

    public event Action<string>? CameraPreempted;

    public ContinuousCameraSession(CameraDeviceItem camera, CameraResolutionOption? targetResolution, string powerlineMode)
    {
        _camera = camera;
        _targetResolution = targetResolution ?? camera.DefaultResolution;
        _powerlineMode = powerlineMode;
    }

    public async Task<bool> StartAsync()
    {
        await StopAsync();
        _isPreempted = false;

        try
        {
            var group = await MediaFrameSourceGroup.FromIdAsync(_camera.GroupId);
            if (group == null) return false;

            _capture = await CameraIlluminanceService.InitializeMediaCaptureWithFallbackAsync(group);
            if (_capture == null) return false;

            _capture.Failed += OnCaptureFailed;
            _capture.CameraStreamStateChanged += OnCameraStreamStateChanged;
            _capture.CaptureDeviceExclusiveControlStatusChanged += OnExclusiveControlStatusChanged;

            _appliedPowerlineStatus = CameraIlluminanceService.ApplyPowerlineFrequency(_capture, _powerlineMode);

            var frameSource = CameraIlluminanceService.ResolveColorFrameSource(_capture, _camera.SourceId);
            if (frameSource == null)
            {
                await StopAsync();
                return false;
            }

            var appliedFormat = await CameraIlluminanceService.SelectTargetFormatAsync(frameSource, _targetResolution);
            _activeWidth = (int)(appliedFormat?.VideoFormat.Width ?? frameSource.CurrentFormat?.VideoFormat.Width ?? 0);
            _activeHeight = (int)(appliedFormat?.VideoFormat.Height ?? frameSource.CurrentFormat?.VideoFormat.Height ?? 0);
            _activeNominalRange = CameraIlluminanceService.GetFormatNominalRange(appliedFormat ?? frameSource.CurrentFormat);

            _warmupFrames = 0;
            _reader = await _capture.CreateFrameReaderAsync(frameSource);
            _reader.FrameArrived += OnFrameArrived;

            if (await _reader.StartAsync() != MediaFrameReaderStartStatus.Success)
            {
                await StopAsync();
                return false;
            }

            _isRunning = true;
            _lastFrameTime = DateTime.UtcNow;
            DebugLogger.Log("CAMERA_STREAM", $"連続撮影ストリーム開始: {_camera.DisplayName} ({_activeWidth}x{_activeHeight}, NominalRange={_activeNominalRange}), フリッカー対策={_appliedPowerlineStatus}");
            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("CAMERA_STREAM_ERROR", $"連続撮影ストリーム開始失敗: {ex.Message}");
            await StopAsync();
            return false;
        }
    }

    private void OnCaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs errorEventArgs)
    {
        _isRunning = false;
        _isPreempted = true;
        DebugLogger.Log("CAMERA_STREAM_FAILED", $"連続撮影ストリーム切断検知: {errorEventArgs.Message}");
        CameraPreempted?.Invoke(errorEventArgs.Message);
    }

    private void OnCameraStreamStateChanged(MediaCapture sender, object args)
    {
        try
        {
            var state = sender.CameraStreamState;
            if (state is CameraStreamState.Shutdown or CameraStreamState.BlockedForPrivacy)
            {
                _isRunning = false;
                _isPreempted = true;
                DebugLogger.Log("CAMERA_PREEMPTED", $"カメラストリーム状態変化によりセッションを解放します: State={state}");
                CameraPreempted?.Invoke($"CameraStreamState={state}");
            }
        }
        catch { }
    }

    private void OnExclusiveControlStatusChanged(MediaCapture sender, MediaCaptureDeviceExclusiveControlStatusChangedEventArgs args)
    {
        if (args.Status == MediaCaptureDeviceExclusiveControlStatus.SharedReadOnlyAvailable)
        {
            // 他アプリ（Windows Hello / Zoom / Teams 等）が排他制御を要求したため即座に譲る
            _isRunning = false;
            _isPreempted = true;
            DebugLogger.Log("CAMERA_PREEMPTED", "他プロセス（Windows Hello / 他カメラアプリ等）による排他制御要求を検知したためカメラを解放します。");
            CameraPreempted?.Invoke("ExclusiveControlPreempted");
        }
    }

    private async void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (!_isRunning) return;

        // 計測ループ周期(500ms)に歩調を合わせて450ms間隔で間引き、無駄なCPU解析を削減
        lock (_lock)
        {
            if (_latestMeasurement != null && (DateTime.UtcNow - _lastFrameTime).TotalMilliseconds < 450) return;
        }

        if (Interlocked.CompareExchange(ref _isProcessingFrame, 1, 0) != 0) return;

        try
        {
            PowerEfficiencyService.ApplyBackgroundThreadEfficiency();

            using var frameRef = sender.TryAcquireLatestFrame();
            var videoFrame = frameRef?.VideoMediaFrame;
            if (videoFrame == null) return;

            // ストリーム開始直後のAE未収束フレーム（最初の2フレーム）は破棄する
            _warmupFrames++;
            if (_warmupFrames < 3)
            {
                lock (_lock) { _lastFrameTime = DateTime.UtcNow; }
                return;
            }

            var frameMeta = CameraIlluminanceService.ExtractCaptureMetadata(frameRef!, _activeNominalRange);
            var bitmap = await CameraIlluminanceService.GetCpuSoftwareBitmapAsync(videoFrame);
            if (bitmap == null) return;

            try
            {
                int w = bitmap.PixelWidth;
                int h = bitmap.PixelHeight;
                var metrics = CameraIlluminanceService.AnalyzeFrameMetrics(bitmap, frameMeta);

                SoftwareBitmap? clonedForDebug = null;
                if (DebugLogger.IsEnabled)
                {
                    try
                    {
                        clonedForDebug = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                    }
                    catch { }
                }

                lock (_lock)
                {
                    _lastFrameTime = DateTime.UtcNow;
                    _latestBitmapClone?.Dispose();
                    _latestBitmapClone = clonedForDebug;
                    _latestMeasurement = new IlluminanceMeasurement(
                        NormalizedScore: metrics.NormalizedScore,
                        RawMedianY: metrics.MedianY,
                        LinearBaseLuma: metrics.LinearBaseLuma,
                        DarkDampingFactor: metrics.DarkDampingFactor,
                        HighLightMultiplier: metrics.HighLightMultiplier,
                        NoiseLevel: metrics.PureNoise,
                        NormalizedNoise: metrics.NormalizedNoise,
                        DarkRatio: metrics.DarkRatio,
                        BrightRatio: metrics.BrightRatio,
                        ClippedRatio: metrics.ClippedRatio,
                        AppliedPowerlineFrequency: _appliedPowerlineStatus,
                        Width: w,
                        Height: h,
                        CameraName: _camera.DisplayName,
                        SavedImageFileName: null,
                        EstimationMode: metrics.EstimationMode,
                        ExposureTimeMs: metrics.ExposureTimeMs,
                        IsoSpeed: metrics.IsoSpeed,
                        Ev100: metrics.Ev100,
                        NominalRange: metrics.NominalRange
                    );
                }
            }
            finally
            {
                if (!ReferenceEquals(bitmap, videoFrame.SoftwareBitmap))
                {
                    bitmap.Dispose();
                }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _isProcessingFrame, 0);
        }
    }

    public async Task<IlluminanceMeasurement?> GetLatestMeasurementAsync()
    {
        if (!_isRunning) return null;

        IlluminanceMeasurement? current;
        SoftwareBitmap? bitmapToSave = null;

        lock (_lock)
        {
            if (_latestMeasurement == null) return null;
            if ((DateTime.UtcNow - _lastFrameTime).TotalSeconds > 3.5)
            {
                _isRunning = false;
                return null;
            }
            current = _latestMeasurement;
            if (DebugLogger.IsEnabled && _latestBitmapClone != null)
            {
                bitmapToSave = _latestBitmapClone;
                _latestBitmapClone = null;
            }
        }

        if (bitmapToSave != null)
        {
            try
            {
                string? savedName = await DebugLogger.SaveCapturedImageAsync(bitmapToSave, DateTime.Now);
                if (savedName != null)
                {
                    current = current with { SavedImageFileName = savedName };
                }
            }
            finally
            {
                bitmapToSave.Dispose();
            }
        }

        return current;
    }

    public async Task StopAsync()
    {
        _isRunning = false;
        await _stopLock.WaitAsync();
        try
        {
            if (_reader != null)
            {
                var reader = _reader;
                _reader = null;
                reader.FrameArrived -= OnFrameArrived;
                try { await reader.StopAsync(); } catch { }
                try { reader.Dispose(); } catch { }
            }

            if (_capture != null)
            {
                var capture = _capture;
                _capture = null;
                capture.Failed -= OnCaptureFailed;
                capture.CameraStreamStateChanged -= OnCameraStreamStateChanged;
                capture.CaptureDeviceExclusiveControlStatusChanged -= OnExclusiveControlStatusChanged;
                try { capture.Dispose(); } catch { }
            }

            lock (_lock)
            {
                _latestBitmapClone?.Dispose();
                _latestBitmapClone = null;
                _latestMeasurement = null;
                _lastFrameTime = DateTime.MinValue;
            }
        }
        finally
        {
            _stopLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stopLock.Dispose();
    }
}

public sealed class CameraIlluminanceService
{
    // Windows Media Foundation 標準属性 GUID
    private static readonly Guid GuidCaptureMetadata = new("2ebe23a8-faf5-444a-a6a2-eb810880ab5d"); // MFSampleExtension_CaptureMetadata
    private static readonly Guid GuidExposureTime = new("16b9ae99-cd84-4063-879d-a28c7633729e");    // MF_CAPTURE_METADATA_EXPOSURE_TIME (UINT64, 100ns)
    private static readonly Guid GuidIsoSpeed = new("e528a68f-b2e3-44fe-8b65-07bf4b5a13ff");        // MF_CAPTURE_METADATA_ISO_SPEED (UINT32)
    private static readonly Guid GuidIsoGains = new("05802ac9-0e1d-41c7-a8c8-7e7369f84e1e");        // MF_CAPTURE_METADATA_ISO_GAINS (AnalogGain, DigitalGain)
    private static readonly Guid GuidIsoGainsAlt = new("13b8a881-54ee-4c57-a4b7-8aa2ef16a653");     // MF_CAPTURE_METADATA_ISO_GAINS (alt)
    private static readonly Guid GuidWhiteBalance = new("c736fd77-0fb9-4e2e-97a2-fcd490739ee9");    // MF_CAPTURE_METADATA_WHITEBALANCE (UINT32, Kelvin)
    private static readonly Guid GuidNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");    // MF_MT_VIDEO_NOMINAL_RANGE (1=0..255, 2=16..235)

    // EV100 [-1.5 .. +11.5] (13EV = 8192倍の物理照度レンジ) を
    // ErgonomicCurveInterpolator の対数知覚軸 ln(score + 25) 上で均等配置するスティーブンスべき則定数
    private const double EvMin = -1.5;
    private const double EvSpan = 13.0;
    private static readonly double PerceptualEvAlpha = Math.Log2(725.0 / 25.0) / EvSpan; // ≈ 0.37369

    // IEC 61966-2-1 正確 sRGB EOTF テーブル (0.0..1.0 および 0.0..255.0 スケール)
    private static readonly double[] LinearUnitLut = CreateLinearUnitLut();
    private static readonly double[] LinearLumaLut = CreateLinearLumaLut(LinearUnitLut);
    // Limited/Studio Range (16..235) -> Full Range (0..255) 正規化テーブル
    private static readonly byte[] IdentityByteLut = CreateIdentityByteLut();
    private static readonly byte[] LimitedToFullByteLut = CreateLimitedToFullByteLut();

    private static double[] CreateLinearUnitLut()
    {
        var lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            double s = i / 255.0;
            lut[i] = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    private static double[] CreateLinearLumaLut(double[] unitLut)
    {
        var lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = unitLut[i] * 255.0;
        }
        return lut;
    }

    private static byte[] CreateIdentityByteLut()
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)i;
        return lut;
    }

    private static byte[] CreateLimitedToFullByteLut()
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int scaled = (int)Math.Round((i - 16) * 255.0 / 219.0);
            lut[i] = (byte)Math.Clamp(scaled, 0, 255);
        }
        return lut;
    }

    public async Task<IReadOnlyList<CameraDeviceItem>> DiscoverColorCamerasAsync()
    {
        var result = new List<CameraDeviceItem>();
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();

            foreach (var group in groups)
            {
                if (group.Id.StartsWith(@"\\?\SWD#SGDEVAPI", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var info in group.SourceInfos)
                {
                    if (info.SourceKind != MediaFrameSourceKind.Color)
                        continue;

                    var resolutions = await QuerySupportedResolutionsAsync(group, info.Id);
                    var defaultRes = SelectWidestAspectLowestResolution(resolutions);

                    result.Add(new CameraDeviceItem(
                        Id: info.Id,
                        GroupId: group.Id,
                        SourceId: info.Id,
                        DisplayName: group.DisplayName,
                        SupportedResolutions: resolutions,
                        DefaultResolution: defaultRes
                    ));
                }
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("CAMERA_DISCOVER_ERROR", $"カメラ列挙中に例外発生: {ex.Message}");
        }
        return result;
    }

    private static async Task<IReadOnlyList<CameraResolutionOption>> QuerySupportedResolutionsAsync(
        MediaFrameSourceGroup group,
        string sourceId)
    {
        MediaCapture? cap = null;
        try
        {
            cap = await InitializeMediaCaptureWithFallbackAsync(group);
            if (cap == null) return [];

            var frameSource = ResolveColorFrameSource(cap, sourceId);
            if (frameSource == null) return [];

            return frameSource.SupportedFormats
                .Where(f => f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0)
                .Select(f => new CameraResolutionOption((int)f.VideoFormat.Width, (int)f.VideoFormat.Height))
                .Distinct()
                .OrderBy(r => r.PixelCount)
                .ThenBy(r => r.Width)
                .ToList();
        }
        catch
        {
            return [];
        }
        finally
        {
            cap?.Dispose();
        }
    }

    public static CameraResolutionOption? SelectWidestAspectLowestResolution(
        IReadOnlyList<CameraResolutionOption> resolutions)
    {
        if (resolutions.Count == 0) return null;

        var candidates = resolutions.Where(r => r.Width >= 160 && r.Height >= 120).ToList();
        if (candidates.Count == 0) candidates = resolutions.ToList();

        var maxPixelFormat = candidates
            .OrderByDescending(r => r.PixelCount)
            .First();
        double widestAspect = maxPixelFormat.AspectRatio;

        var matchingAspectGroup = candidates
            .Where(r => Math.Abs(r.AspectRatio - widestAspect) <= 0.03)
            .OrderBy(r => r.PixelCount)
            .ThenBy(r => r.Width)
            .ToList();

        return matchingAspectGroup.FirstOrDefault() ?? candidates.OrderBy(r => r.PixelCount).First();
    }

    public async Task<IlluminanceMeasurement?> MeasureOnceAsync(
        CameraDeviceItem camera,
        CameraResolutionOption? targetResolution = null,
        string powerlineMode = "Auto",
        CancellationToken ct = default)
    {
        MediaCapture? capture = null;
        MediaFrameReader? reader = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            var group = await MediaFrameSourceGroup.FromIdAsync(camera.GroupId);
            if (group == null || ct.IsCancellationRequested) return null;

            capture = await InitializeMediaCaptureWithFallbackAsync(group);
            if (capture == null || ct.IsCancellationRequested) return null;

            string appliedPowerline = ApplyPowerlineFrequency(capture, powerlineMode);

            var frameSource = ResolveColorFrameSource(capture, camera.SourceId);
            if (frameSource == null || ct.IsCancellationRequested) return null;

            var desiredRes = targetResolution ?? camera.DefaultResolution;
            var appliedFormat = await SelectTargetFormatAsync(frameSource, desiredRes);
            uint nominalRange = GetFormatNominalRange(appliedFormat ?? frameSource.CurrentFormat);

            reader = await capture.CreateFrameReaderAsync(frameSource);
            var tcs = new TaskCompletionSource<(FrameVisualMetrics metrics, int w, int h, string? savedFile)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int frameCount = 0;
            int processing = 0;

            // 適応型 AE 収束判定用の直前フレーム状態
            double? prevMedianY = null;
            double? prevExpMs = null;
            double? prevIso = null;

            reader.FrameArrived += async (sender, _) =>
            {
                if (tcs.Task.IsCompleted || ct.IsCancellationRequested) return;
                if (Interlocked.CompareExchange(ref processing, 1, 0) != 0) return;

                try
                {
                    PowerEfficiencyService.ApplyBackgroundThreadEfficiency();

                    using var frameRef = sender.TryAcquireLatestFrame();
                    var videoFrame = frameRef?.VideoMediaFrame;
                    if (videoFrame == null) return;

                    frameCount++;
                    // コールドスタート直後の最低2フレームは常にスキップ
                    if (frameCount < 3) return;

                    var frameMeta = ExtractCaptureMetadata(frameRef!, nominalRange);
                    var bitmap = await GetCpuSoftwareBitmapAsync(videoFrame);
                    if (bitmap == null) return;

                    try
                    {
                        if (tcs.Task.IsCompleted || ct.IsCancellationRequested) return;

                        var metrics = AnalyzeFrameMetrics(bitmap, frameMeta);
                        bool aeSettled = false;

                        if (frameCount >= 4 && prevMedianY is double pY)
                        {
                            bool yStable = Math.Abs(metrics.MedianY - pY) <= 3.0;
                            bool expStable = prevExpMs == null || metrics.ExposureTimeMs == null ||
                                             Math.Abs(metrics.ExposureTimeMs.Value - prevExpMs.Value) <= Math.Max(0.5, prevExpMs.Value * 0.05);
                            bool isoStable = prevIso == null || metrics.IsoSpeed == null ||
                                             Math.Abs(metrics.IsoSpeed.Value - prevIso.Value) <= Math.Max(25.0, prevIso.Value * 0.05);
                            aeSettled = yStable && expStable && isoStable;
                        }

                        prevMedianY = metrics.MedianY;
                        prevExpMs = metrics.ExposureTimeMs;
                        prevIso = metrics.IsoSpeed;

                        // AE 収束済み（最短4フレーム目）、または最大12フレーム目で確定
                        if (aeSettled || frameCount >= 12)
                        {
                            int w = bitmap.PixelWidth;
                            int h = bitmap.PixelHeight;
                            string? savedFile = await DebugLogger.SaveCapturedImageAsync(bitmap, DateTime.Now);
                            tcs.TrySetResult((metrics, w, h, savedFile));
                        }
                    }
                    finally
                    {
                        if (!ReferenceEquals(bitmap, videoFrame.SoftwareBitmap))
                        {
                            bitmap.Dispose();
                        }
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref processing, 0);
                }
            };

            using var cancelReg = ct.Register(() => tcs.TrySetResult(null));

            if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success)
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(4500);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            try { await reader.StopAsync(); } catch { }

            if (ct.IsCancellationRequested || completed != tcs.Task || tcs.Task.Result is not { } result)
                return null;

            int finalW = result.w > 0 ? result.w : (int)(appliedFormat?.VideoFormat.Width ?? 0);
            int finalH = result.h > 0 ? result.h : (int)(appliedFormat?.VideoFormat.Height ?? 0);

            return new IlluminanceMeasurement(
                NormalizedScore: result.metrics.NormalizedScore,
                RawMedianY: result.metrics.MedianY,
                LinearBaseLuma: result.metrics.LinearBaseLuma,
                DarkDampingFactor: result.metrics.DarkDampingFactor,
                HighLightMultiplier: result.metrics.HighLightMultiplier,
                NoiseLevel: result.metrics.PureNoise,
                NormalizedNoise: result.metrics.NormalizedNoise,
                DarkRatio: result.metrics.DarkRatio,
                BrightRatio: result.metrics.BrightRatio,
                ClippedRatio: result.metrics.ClippedRatio,
                AppliedPowerlineFrequency: appliedPowerline,
                Width: finalW,
                Height: finalH,
                CameraName: camera.DisplayName,
                SavedImageFileName: result.savedFile,
                EstimationMode: result.metrics.EstimationMode,
                ExposureTimeMs: result.metrics.ExposureTimeMs,
                IsoSpeed: result.metrics.IsoSpeed,
                Ev100: result.metrics.Ev100,
                NominalRange: result.metrics.NominalRange
            );
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("MEASURE_ONCE_ERROR", $"単発計測中に例外発生: {ex.Message}");
            return null;
        }
        finally
        {
            try { reader?.Dispose(); } catch { }
            try { capture?.Dispose(); } catch { }
        }
    }

    internal static uint GetFormatNominalRange(MediaFrameFormat? format)
    {
        if (format == null) return 0;
        try
        {
            if (format.Properties.TryGetValue(GuidNominalRange, out var val))
            {
                return val switch
                {
                    uint u => u,
                    int i => (uint)Math.Max(0, i),
                    _ => Convert.ToUInt32(val)
                };
            }
        }
        catch { }
        return 0;
    }

    internal static CaptureFrameMetadata ExtractCaptureMetadata(MediaFrameReference frameRef, uint nominalRange)
    {
        double? expSec = null;
        double? isoSpeed = null;
        float? analogGain = null;
        float? digitalGain = null;
        uint? wbKelvin = null;

        try
        {
            if (frameRef.Properties.TryGetValue(GuidCaptureMetadata, out var metaObj) &&
                metaObj is IReadOnlyDictionary<Guid, object> meta)
            {
                if (meta.TryGetValue(GuidExposureTime, out var expVal))
                {
                    ulong exp100ns = expVal switch
                    {
                        ulong u => u,
                        long l when l > 0 => (ulong)l,
                        uint u32 => u32,
                        _ => 0UL
                    };
                    if (exp100ns > 0)
                    {
                        double sec = exp100ns / 10_000_000.0;
                        if (sec >= 1e-5 && sec <= 2.0)
                        {
                            expSec = sec;
                        }
                    }
                }

                if (meta.TryGetValue(GuidIsoSpeed, out var isoVal))
                {
                    double iso = isoVal switch
                    {
                        uint u => u,
                        int i when i > 0 => i,
                        ulong ul => ul,
                        _ => 0.0
                    };
                    if (iso is >= 10.0 and <= 500000.0)
                    {
                        isoSpeed = iso;
                    }
                }

                if ((meta.TryGetValue(GuidIsoGains, out var gainsObj) || meta.TryGetValue(GuidIsoGainsAlt, out gainsObj)) &&
                    gainsObj is byte[] gainBytes && gainBytes.Length >= 8)
                {
                    float ag = BitConverter.ToSingle(gainBytes, 0);
                    float dg = BitConverter.ToSingle(gainBytes, 4);
                    if (float.IsFinite(ag) && ag > 0.0f) analogGain = ag;
                    if (float.IsFinite(dg) && dg > 0.0f) digitalGain = dg;
                }

                if (meta.TryGetValue(GuidWhiteBalance, out var wbVal))
                {
                    uint wb = wbVal switch
                    {
                        uint u => u,
                        int i when i > 0 => (uint)i,
                        _ => 0u
                    };
                    if (wb > 0) wbKelvin = wb;
                }
            }
        }
        catch { }

        return new CaptureFrameMetadata(expSec, isoSpeed, analogGain, digitalGain, wbKelvin, nominalRange);
    }

    internal static string ApplyPowerlineFrequency(MediaCapture capture, string preferredMode)
    {
        try
        {
            var ctrl = capture.VideoDeviceController;
            string mode = (preferredMode ?? "Auto").Trim();

            if (mode.Equals("60Hz", StringComparison.OrdinalIgnoreCase))
            {
                if (ctrl.TrySetPowerlineFrequency(PowerlineFrequency.SixtyHertz))
                    return "60Hz";
            }
            else if (mode.Equals("50Hz", StringComparison.OrdinalIgnoreCase))
            {
                if (ctrl.TrySetPowerlineFrequency(PowerlineFrequency.FiftyHertz))
                    return "50Hz";
            }
            else
            {
                if (ctrl.TrySetPowerlineFrequency(PowerlineFrequency.Auto))
                {
                    if (ctrl.TryGetPowerlineFrequency(out var actual) && actual != PowerlineFrequency.Auto)
                    {
                        return FormatPowerlineEnum(actual);
                    }
                    return "Auto";
                }

                if (ctrl.TrySetPowerlineFrequency(PowerlineFrequency.FiftyHertz))
                {
                    return "50Hz (AutoFallback)";
                }
            }

            if (ctrl.TryGetPowerlineFrequency(out var current))
            {
                return FormatPowerlineEnum(current);
            }
        }
        catch { }

        return "Unsupported";
    }

    private static string FormatPowerlineEnum(PowerlineFrequency freq) => freq switch
    {
        PowerlineFrequency.Auto => "Auto",
        PowerlineFrequency.FiftyHertz => "50Hz",
        PowerlineFrequency.SixtyHertz => "60Hz",
        PowerlineFrequency.Disabled => "Disabled",
        _ => freq.ToString()
    };

    internal static async Task<MediaCapture?> InitializeMediaCaptureWithFallbackAsync(MediaFrameSourceGroup group)
    {
        var cap = new MediaCapture();
        try
        {
            await cap.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video
            });
            return cap;
        }
        catch
        {
            cap.Dispose();
        }

        var sharedCap = new MediaCapture();
        try
        {
            await sharedCap.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Auto,
                StreamingCaptureMode = StreamingCaptureMode.Video
            });
            return sharedCap;
        }
        catch
        {
            sharedCap.Dispose();
            return null;
        }
    }

    internal static MediaFrameSource? ResolveColorFrameSource(MediaCapture capture, string preferredSourceId)
    {
        if (capture.FrameSources.TryGetValue(preferredSourceId, out var directSource))
            return directSource;

        return capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
               ?? capture.FrameSources.Values.FirstOrDefault();
    }

    internal static async Task<MediaFrameFormat?> SelectTargetFormatAsync(
        MediaFrameSource frameSource,
        CameraResolutionOption? targetResolution)
    {
        try
        {
            MediaFrameFormat? chosen = null;

            if (targetResolution != null)
            {
                chosen = frameSource.SupportedFormats
                    .Where(f => f.VideoFormat.Width == targetResolution.Width &&
                                f.VideoFormat.Height == targetResolution.Height)
                    .OrderByDescending(f => f.FrameRate.Numerator / (double)Math.Max(1u, f.FrameRate.Denominator))
                    .FirstOrDefault();
            }

            if (chosen == null)
            {
                var resolutions = frameSource.SupportedFormats
                    .Where(f => f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0)
                    .Select(f => new CameraResolutionOption((int)f.VideoFormat.Width, (int)f.VideoFormat.Height))
                    .Distinct()
                    .ToList();

                var fallbackRes = SelectWidestAspectLowestResolution(resolutions);
                if (fallbackRes != null)
                {
                    chosen = frameSource.SupportedFormats
                        .FirstOrDefault(f => f.VideoFormat.Width == fallbackRes.Width &&
                                             f.VideoFormat.Height == fallbackRes.Height);
                }
            }

            chosen ??= frameSource.SupportedFormats.FirstOrDefault();

            if (chosen != null)
            {
                await frameSource.SetFormatAsync(chosen);
                return chosen;
            }
        }
        catch { }

        return frameSource.CurrentFormat;
    }

    internal static async Task<SoftwareBitmap?> GetCpuSoftwareBitmapAsync(VideoMediaFrame videoFrame)
    {
        if (videoFrame.SoftwareBitmap != null)
            return videoFrame.SoftwareBitmap;

        if (videoFrame.Direct3DSurface != null)
        {
            try
            {
                return await SoftwareBitmap.CreateCopyFromSurfaceAsync(
                    videoFrame.Direct3DSurface, BitmapAlphaMode.Ignore);
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// 物理露出メタデータ（MFSampleExtension_CaptureMetadata: 露出時間・ISO感度）と
    /// ArrayPool再利用ゼロアロケーション1パス画像解析を組み合わせたハイブリッド照度推定。
    /// メタデータ対応カメラでは AE/AGC の自動露出補正を打ち消した真の環境照度（EV100）を算出し、
    /// 非対応カメラではフォーマット一貫性・エッジ除外・バイモーダル耐性を備えた画像ベース推定へ自動フォールバックする。
    /// </summary>
    internal static FrameVisualMetrics AnalyzeFrameMetrics(SoftwareBitmap bitmap, CaptureFrameMetadata? metadata = null)
    {
        int w = bitmap.PixelWidth;
        int h = bitmap.PixelHeight;
        var fmt = bitmap.BitmapPixelFormat;
        SoftwareBitmap? converted = null;
        byte[]? rentedBuffer = null;

        try
        {
            if (fmt is not (BitmapPixelFormat.Bgra8 or BitmapPixelFormat.Nv12 or BitmapPixelFormat.Yuy2))
            {
                converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                fmt = BitmapPixelFormat.Bgra8;
            }

            var target = converted ?? bitmap;
            int bufSize = fmt switch
            {
                BitmapPixelFormat.Bgra8 => w * h * 4,
                BitmapPixelFormat.Nv12 => w * h * 3 / 2,
                BitmapPixelFormat.Yuy2 => w * h * 2,
                _ => w * h * 4
            };

            rentedBuffer = ArrayPool<byte>.Shared.Rent(bufSize);
            var ibuffer = rentedBuffer.AsBuffer(0, 0, bufSize);
            target.CopyToBuffer(ibuffer);
            byte[] raw = rentedBuffer;

            const int step = 2;
            const int gridCols = 8;
            const int gridRows = 6;
            const int totalBlocks = gridCols * gridRows;
            uint nominalRange = metadata?.NominalRange ?? 0;

            if (w <= step * 2 || h <= step * 2)
            {
                return new FrameVisualMetrics(128, 64, 192, 224, 80, 0, 0, 0, 1.5, 1.5, 0, 1.0, 1.0, 80.0, "Image", null, null, null, nominalRange);
            }

            // NV12/YUY2 が Limited Range (MFNominalRange_16_235 = 2) の場合は 0..255 へ正規化
            byte[] yNormLut = (fmt != BitmapPixelFormat.Bgra8 && nominalRange == 2)
                ? LimitedToFullByteLut
                : IdentityByteLut;

            Span<int> weightedHist = stackalloc int[256];
            weightedHist.Clear();

            Span<long> blockLumSum = stackalloc long[totalBlocks];
            Span<int> blockPixCount = stackalloc int[totalBlocks];
            Span<long> blockLapSum = stackalloc long[totalBlocks];
            Span<int> blockLapCount = stackalloc int[totalBlocks];
            Span<long> blockChromaSum = stackalloc long[totalBlocks];
            Span<int> blockChromaCount = stackalloc int[totalBlocks];
            blockLumSum.Clear();
            blockPixCount.Clear();
            blockLapSum.Clear();
            blockLapCount.Clear();
            blockChromaSum.Clear();
            blockChromaCount.Clear();

            // 空間重み付け：モニター光が当たりやすい中央下部（人物・顔）は重み1、上部環境は重み4、左右環境は重み3
            int personTopY = (h * 40) / 100;
            int personLeftX = (w * 22) / 100;
            int personRightX = (w * 78) / 100;

            long totalWeight = 0;
            long weightedDark = 0;
            long weightedBright = 0;
            long weightedClipped = 0;

            if (fmt == BitmapPixelFormat.Nv12)
            {
                int uvPlaneOffset = w * h;
                for (int y = step; y < h - step; y += step)
                {
                    int rowOffset = y * w;
                    int prevRowOffset = (y - 1) * w;
                    int nextRowOffset = (y + 1) * w;
                    int uvRowOffset = uvPlaneOffset + (y / 2) * w;
                    int by = Math.Clamp((y * gridRows) / h, 0, gridRows - 1);
                    int blockRowBase = by * gridCols;
                    bool inUpperAmbient = y < personTopY;

                    for (int x = step; x < w - step; x += step)
                    {
                        int idx = rowOffset + x;
                        int lum = yNormLut[raw[idx]];
                        int weight = inUpperAmbient ? 4 : ((x >= personLeftX && x <= personRightX) ? 1 : 3);

                        weightedHist[lum] += weight;
                        totalWeight += weight;
                        if (lum < 55) weightedDark += weight;
                        else if (lum >= 235)
                        {
                            weightedBright += weight;
                            if (lum >= 248) weightedClipped += weight;
                        }

                        int bx = Math.Clamp((x * gridCols) / w, 0, gridCols - 1);
                        int bIdx = blockRowBase + bx;
                        blockLumSum[bIdx] += lum;
                        blockPixCount[bIdx]++;

                        // 隣接1pxラプラシアン＋1次勾配エッジ除外（テクスチャ誤検出を抑制）
                        int lumL = yNormLut[raw[idx - 1]];
                        int lumR = yNormLut[raw[idx + 1]];
                        int lumU = yNormLut[raw[prevRowOffset + x]];
                        int lumD = yNormLut[raw[nextRowOffset + x]];
                        int gradH = Math.Abs(lumR - lumL);
                        int gradV = Math.Abs(lumD - lumU);
                        int d2H = Math.Abs((lum << 1) - lumL - lumR);
                        int d2V = Math.Abs((lum << 1) - lumU - lumD);
                        if (gradH <= 20 && gradV <= 20 && d2H <= 24 && d2V <= 24)
                        {
                            blockLapSum[bIdx] += d2H + d2V;
                            blockLapCount[bIdx] += 2;

                            int uvIdx = uvRowOffset + (x & ~1);
                            int uvRightIdx = uvRowOffset + ((x + 2) & ~1);
                            if (uvRightIdx + 1 < bufSize)
                            {
                                int dU = Math.Abs(raw[uvIdx] - raw[uvRightIdx]);
                                int dV = Math.Abs(raw[uvIdx + 1] - raw[uvRightIdx + 1]);
                                if (dU <= 16 && dV <= 16)
                                {
                                    blockChromaSum[bIdx] += dU + dV;
                                    blockChromaCount[bIdx] += 2;
                                }
                            }
                        }
                    }
                }
            }
            else if (fmt == BitmapPixelFormat.Yuy2)
            {
                int strideBytes = w * 2;
                for (int y = step; y < h - step; y += step)
                {
                    int rowOffset = y * strideBytes;
                    int prevRowOffset = (y - 1) * strideBytes;
                    int nextRowOffset = (y + 1) * strideBytes;
                    int by = Math.Clamp((y * gridRows) / h, 0, gridRows - 1);
                    int blockRowBase = by * gridCols;
                    bool inUpperAmbient = y < personTopY;

                    for (int x = step; x < w - step; x += step)
                    {
                        int idx = rowOffset + x * 2;
                        int lum = yNormLut[raw[idx]];
                        int weight = inUpperAmbient ? 4 : ((x >= personLeftX && x <= personRightX) ? 1 : 3);

                        weightedHist[lum] += weight;
                        totalWeight += weight;
                        if (lum < 55) weightedDark += weight;
                        else if (lum >= 235)
                        {
                            weightedBright += weight;
                            if (lum >= 248) weightedClipped += weight;
                        }

                        int bx = Math.Clamp((x * gridCols) / w, 0, gridCols - 1);
                        int bIdx = blockRowBase + bx;
                        blockLumSum[bIdx] += lum;
                        blockPixCount[bIdx]++;

                        int lumL = yNormLut[raw[idx - 2]];
                        int lumR = yNormLut[raw[idx + 2]];
                        int lumU = yNormLut[raw[prevRowOffset + x * 2]];
                        int lumD = yNormLut[raw[nextRowOffset + x * 2]];
                        int gradH = Math.Abs(lumR - lumL);
                        int gradV = Math.Abs(lumD - lumU);
                        int d2H = Math.Abs((lum << 1) - lumL - lumR);
                        int d2V = Math.Abs((lum << 1) - lumU - lumD);
                        if (gradH <= 20 && gradV <= 20 && d2H <= 24 && d2V <= 24)
                        {
                            blockLapSum[bIdx] += d2H + d2V;
                            blockLapCount[bIdx] += 2;

                            int macroIdx = rowOffset + (x & ~1) * 2;
                            int macroRightIdx = rowOffset + ((x + 2) & ~1) * 2;
                            if (macroRightIdx + 3 < bufSize)
                            {
                                int dU = Math.Abs(raw[macroIdx + 1] - raw[macroRightIdx + 1]);
                                int dV = Math.Abs(raw[macroIdx + 3] - raw[macroRightIdx + 3]);
                                if (dU <= 16 && dV <= 16)
                                {
                                    blockChromaSum[bIdx] += dU + dV;
                                    blockChromaCount[bIdx] += 2;
                                }
                            }
                        }
                    }
                }
            }
            else // Bgra8
            {
                int strideBytes = w * 4;
                for (int y = step; y < h - step; y += step)
                {
                    int rowOffset = y * strideBytes;
                    int prevRowOffset = (y - 1) * strideBytes;
                    int nextRowOffset = (y + 1) * strideBytes;
                    int by = Math.Clamp((y * gridRows) / h, 0, gridRows - 1);
                    int blockRowBase = by * gridCols;
                    bool inUpperAmbient = y < personTopY;

                    for (int x = step; x < w - step; x += step)
                    {
                        int idx = rowOffset + x * 4;
                        int b = raw[idx];
                        int g = raw[idx + 1];
                        int r = raw[idx + 2];
                        int lum = (77 * r + 150 * g + 29 * b) >> 8;

                        int weight = inUpperAmbient ? 4 : ((x >= personLeftX && x <= personRightX) ? 1 : 3);
                        weightedHist[lum] += weight;
                        totalWeight += weight;
                        if (lum < 55) weightedDark += weight;
                        else if (lum >= 235)
                        {
                            weightedBright += weight;
                            if (lum >= 248) weightedClipped += weight;
                        }

                        int bx = Math.Clamp((x * gridCols) / w, 0, gridCols - 1);
                        int bIdx = blockRowBase + bx;
                        blockLumSum[bIdx] += lum;
                        blockPixCount[bIdx]++;

                        int idxL = idx - 4;
                        int lumL = (77 * raw[idxL + 2] + 150 * raw[idxL + 1] + 29 * raw[idxL]) >> 8;
                        int idxR = idx + 4;
                        int lumR = (77 * raw[idxR + 2] + 150 * raw[idxR + 1] + 29 * raw[idxR]) >> 8;
                        int idxU = prevRowOffset + x * 4;
                        int lumU = (77 * raw[idxU + 2] + 150 * raw[idxU + 1] + 29 * raw[idxU]) >> 8;
                        int idxD = nextRowOffset + x * 4;
                        int lumD = (77 * raw[idxD + 2] + 150 * raw[idxD + 1] + 29 * raw[idxD]) >> 8;

                        int gradH = Math.Abs(lumR - lumL);
                        int gradV = Math.Abs(lumD - lumU);
                        int d2H = Math.Abs((lum << 1) - lumL - lumR);
                        int d2V = Math.Abs((lum << 1) - lumU - lumD);
                        if (gradH <= 20 && gradV <= 20 && d2H <= 24 && d2V <= 24)
                        {
                            blockLapSum[bIdx] += d2H + d2V;
                            blockLapCount[bIdx] += 2;

                            // NV12/YUY2 と同一の BT.601 Cb/Cr スケール・2px間隔に統一
                            int idxR2 = idx + 8;
                            if (idxR2 + 2 < bufSize)
                            {
                                int dr = r - raw[idxR2 + 2];
                                int dg = g - raw[idxR2 + 1];
                                int db = b - raw[idxR2];
                                int dU = Math.Abs((-43 * dr - 85 * dg + 128 * db) >> 8);
                                int dV = Math.Abs((128 * dr - 107 * dg - 21 * db) >> 8);
                                if (dU <= 16 && dV <= 16)
                                {
                                    blockChromaSum[bIdx] += dU + dV;
                                    blockChromaCount[bIdx] += 2;
                                }
                            }
                        }
                    }
                }
            }

            if (totalWeight == 0)
            {
                return new FrameVisualMetrics(128, 64, 192, 224, 80, 0, 0, 0, 1.5, 1.5, 0, 1.0, 1.0, 80.0, "Image", null, null, null, nominalRange);
            }

            // 正確な初回交差パーセンタイル算出
            long p05Target = Math.Max(1, (long)(totalWeight * 0.05));
            long p10Target = Math.Max(1, (long)(totalWeight * 0.10));
            long p25Target = Math.Max(1, (long)(totalWeight * 0.25));
            long p50Target = Math.Max(1, totalWeight / 2);
            long p75Target = Math.Max(1, (long)(totalWeight * 0.75));
            long p90Target = Math.Max(1, (long)(totalWeight * 0.90));

            int p05 = -1, p10 = -1, p25 = -1, p50 = -1, p75 = -1, p90 = -1;
            long cum = 0;
            for (int i = 0; i < 256; i++)
            {
                cum += weightedHist[i];
                if (p05 < 0 && cum >= p05Target) p05 = i;
                if (p10 < 0 && cum >= p10Target) p10 = i;
                if (p25 < 0 && cum >= p25Target) p25 = i;
                if (p50 < 0 && cum >= p50Target) p50 = i;
                if (p75 < 0 && cum >= p75Target) p75 = i;
                if (p90 < 0 && cum >= p90Target) p90 = i;
            }
            if (p05 < 0) p05 = 0;
            if (p10 < 0) p10 = p05;
            if (p25 < 0) p25 = p10;
            if (p50 < 0) p50 = p25;
            if (p75 < 0) p75 = p50;
            if (p90 < 0) p90 = p75;

            // 外れ値（極端な黒枠5%と天井照明/画面反射ホットスポット上位10%）を除外した環境重み付きトリム線形輝度平均
            double trimmedLinearSum = 0.0;
            long trimmedWeight = 0;
            for (int i = p05; i <= p90; i++)
            {
                int wBin = weightedHist[i];
                if (wBin > 0)
                {
                    trimmedLinearSum += wBin * LinearUnitLut[i];
                    trimmedWeight += wBin;
                }
            }
            double trimmedLinearUnit = trimmedWeight > 0
                ? trimmedLinearSum / trimmedWeight
                : LinearUnitLut[p50];
            double linearBaseLuma = trimmedLinearUnit * 255.0;

            // 孤立櫛歯ギャップ率（デジタルゲイン量子化のみ検出し、窓+暗壁などの双峰性シーン誤反応を防止）
            int combGaps = 0;
            int spanRange = Math.Max(1, p90 - p10);
            if (spanRange >= 20 && totalWeight >= 20000)
            {
                int lo = Math.Max(1, p10);
                int hi = Math.Min(254, p90);
                for (int i = lo; i <= hi; i++)
                {
                    if (weightedHist[i] == 0 && weightedHist[i - 1] > 0 && weightedHist[i + 1] > 0)
                    {
                        combGaps++;
                    }
                }
            }
            double combGapRatio = (double)combGaps / spanRange;

            double darkRatio = (double)weightedDark / totalWeight;
            double brightRatio = (double)weightedBright / totalWeight;
            double clippedRatio = (double)weightedClipped / totalWeight;

            // ブロック別ノイズ推定（下位25%平坦ブロックを採用）
            Span<double> validBlockNoises = stackalloc double[totalBlocks];
            Span<double> validBlockNormNoises = stackalloc double[totalBlocks];
            int validCount = 0;

            for (int i = 0; i < totalBlocks; i++)
            {
                if (blockPixCount[i] < 16 || blockLapCount[i] < 16) continue;

                double avgY = (double)blockLumSum[i] / blockPixCount[i];
                if (avgY < 25.0 || avgY > 242.0) continue;

                double lumaNoise = ((double)blockLapSum[i] / blockLapCount[i]) * 0.5;
                double chromaNoise = blockChromaCount[i] >= 12
                    ? (double)blockChromaSum[i] / blockChromaCount[i]
                    : 0.0;

                double pureNoise = lumaNoise + 0.55 * chromaNoise;
                double normNoise = pureNoise / Math.Sqrt(Math.Max(avgY, 25.0) / 128.0);

                int insertPos = validCount;
                while (insertPos > 0 && validBlockNormNoises[insertPos - 1] > normNoise)
                {
                    validBlockNormNoises[insertPos] = validBlockNormNoises[insertPos - 1];
                    validBlockNoises[insertPos] = validBlockNoises[insertPos - 1];
                    insertPos--;
                }
                validBlockNormNoises[insertPos] = normNoise;
                validBlockNoises[insertPos] = pureNoise;
                validCount++;
            }

            double finalPureNoise;
            double finalNormNoise;
            if (validCount > 0)
            {
                int q25Idx = Math.Clamp((int)(validCount * 0.25), 0, validCount - 1);
                finalPureNoise = validBlockNoises[q25Idx];
                finalNormNoise = validBlockNormNoises[q25Idx];
            }
            else
            {
                finalPureNoise = p50 < 40 ? 4.0 : 1.5;
                finalNormNoise = p50 < 40 ? 4.0 : 1.5;
            }

            // 画像ベース補正係数（フォールバックおよび部分メタデータ時に使用）
            double noiseDamp = finalNormNoise > 1.8
                ? 1.0 + Math.Min(1.2, Math.Pow((finalNormNoise - 1.8) / 1.5, 1.3))
                : 1.0;

            double darkAreaDamp = (darkRatio > 0.25 && brightRatio < 0.08)
                ? 1.0 + Math.Min(0.8, (darkRatio - 0.25) * 1.3)
                : 1.0;

            double gapDamp = combGapRatio > 0.12
                ? 1.0 + Math.Min(0.5, (combGapRatio - 0.12) * 1.8)
                : 1.0;

            double imageDarkDampingFactor = Math.Clamp(noiseDamp * darkAreaDamp * gapDamp, 1.0, 3.0);

            double excessBright = Math.Max(0.0, brightRatio - 0.22);
            double excessClipped = Math.Max(0.0, clippedRatio - 0.18);
            double overallBright = Math.Max(0.0, (p50 - 190.0) / 65.0);

            double imageHighLightMultiplier = Math.Clamp(
                1.0 + excessBright * 2.8 + excessClipped * 4.2 + overallBright * overallBright * 1.4,
                1.0,
                5.0);

            double? expSec = metadata?.ExposureTimeSeconds;
            double? effectiveIso = metadata?.EffectiveIso;

            string estimationMode;
            double darkDampingFactor;
            double highLightMultiplier;
            double normalizedScore;
            double? ev100 = null;

            if (expSec is > 0 && effectiveIso is > 0)
            {
                // Tier 1: 真の物理露出（露出時間 + ISO感度）に基づく EV100 照度算出
                estimationMode = "Exp+ISO";
                double effectiveLinearY = Math.Max(0.0015, trimmedLinearUnit);
                double gainFactor = effectiveIso.Value / 100.0;
                double physicalFlux = effectiveLinearY / (expSec.Value * gainFactor);

                // f/2.0, 18%グレー基準の相対 EV100
                double rawEv100 = Math.Log2((4.0 / 0.18) * physicalFlux);

                // 最短シャッター・最低ISO到達後の白飛び飽和領域を穏やかに外挿
                double clipBoostEv = clippedRatio > 0.12
                    ? Math.Min(1.5, Math.Log2(1.0 + (clippedRatio - 0.12) * 3.5))
                    : 0.0;

                ev100 = rawEv100 + clipBoostEv;

                double evDelta = Math.Max(0.0, ev100.Value - EvMin);
                normalizedScore = Math.Clamp(25.0 * (Math.Pow(2.0, PerceptualEvAlpha * evDelta) - 1.0), 0.0, 1000.0);

                // ログ・表示用の等価補正指標
                darkDampingFactor = 1.0;
                highLightMultiplier = Math.Pow(2.0, clipBoostEv);
            }
            else if (expSec is > 0)
            {
                // Tier 2: 露出時間のみ取得可能（ISOは画像暗所手がかりで保守推定）
                estimationMode = "Exp+Img";
                double estimatedIso = 100.0 * imageDarkDampingFactor * imageDarkDampingFactor;
                double effectiveLinearY = Math.Max(0.0015, trimmedLinearUnit);
                double physicalFlux = effectiveLinearY / (expSec.Value * (estimatedIso / 100.0));
                double rawEv100 = Math.Log2((4.0 / 0.18) * physicalFlux);
                double clipBoostEv = clippedRatio > 0.12
                    ? Math.Min(1.5, Math.Log2(1.0 + (clippedRatio - 0.12) * 3.5))
                    : 0.0;

                ev100 = rawEv100 + clipBoostEv;
                double evDelta = Math.Max(0.0, ev100.Value - EvMin);
                normalizedScore = Math.Clamp(25.0 * (Math.Pow(2.0, PerceptualEvAlpha * evDelta) - 1.0), 0.0, 1000.0);

                darkDampingFactor = imageDarkDampingFactor;
                highLightMultiplier = Math.Pow(2.0, clipBoostEv);
            }
            else
            {
                // Tier 3: メタデータ非対応カメラ向け純粋画像ベースフォールバック
                estimationMode = "Image";
                darkDampingFactor = imageDarkDampingFactor;
                highLightMultiplier = imageHighLightMultiplier;

                double weightedBase = 0.65 * linearBaseLuma + 0.25 * LinearLumaLut[p50] + 0.10 * LinearLumaLut[p75];
                normalizedScore = Math.Clamp((weightedBase * highLightMultiplier) / darkDampingFactor, 0.0, 1000.0);
            }

            return new FrameVisualMetrics(
                MedianY: p50,
                P25Y: p25,
                P75Y: p75,
                P90Y: p90,
                LinearBaseLuma: linearBaseLuma,
                DarkRatio: darkRatio,
                BrightRatio: brightRatio,
                ClippedRatio: clippedRatio,
                PureNoise: finalPureNoise,
                NormalizedNoise: finalNormNoise,
                HistogramGapRatio: combGapRatio,
                DarkDampingFactor: darkDampingFactor,
                HighLightMultiplier: highLightMultiplier,
                NormalizedScore: normalizedScore,
                EstimationMode: estimationMode,
                ExposureTimeMs: expSec is double es ? es * 1000.0 : null,
                IsoSpeed: effectiveIso,
                Ev100: ev100,
                NominalRange: nominalRange
            );
        }
        finally
        {
            if (rentedBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(rentedBuffer);
            }
            converted?.Dispose();
        }
    }
}
