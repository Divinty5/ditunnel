using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using DiTunnel.Core.Profiles;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using Size = Android.Util.Size;

namespace DiTunnel.Android;

[Activity(
    Name = "com.divintyinteractive.ditunnel.QrScannerActivity",
    Label = "@string/qr_scanning",
    Theme = "@android:style/Theme.Material.NoActionBar.Fullscreen",
    ScreenOrientation = ScreenOrientation.Portrait,
    Exported = false)]
public sealed class QrScannerActivity : Activity, TextureView.ISurfaceTextureListener
{
    public const int RequestCode = 47312;
    public const string ResultExtra = "qr_result";
    private const int CameraPermissionRequest = 47313;
    private readonly Handler cameraHandler = new(Looper.MainLooper!);
    private TextureView? preview;
    private CameraDevice? device;
    private CameraCaptureSession? session;
    private Surface? previewSurface;
    private ImageReader? reader;
    private Size? bufferSize;
    private int sensorOrientation;
    private bool frontFacing;
    private int generation;
    private int decoding;
    private bool resumed;
    private bool opening;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Title = App.L.T("Сканирование QR-кода");
        var root = new FrameLayout(this) { Background = new ColorDrawable(Color.Black) };
        preview = new TextureView(this) { SurfaceTextureListener = this };
        root.AddView(preview, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        var hint = new TextView(this)
        {
            Text = App.L.T("Наведите камеру на QR-код"),
            TextSize = 18,
            Gravity = GravityFlags.Center
        };
        hint.SetTextColor(Color.White);
        hint.SetBackgroundColor(Color.Argb(150, 0, 0, 0));
        root.AddView(hint, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 150, GravityFlags.Bottom)
        {
            BottomMargin = 120
        });
        SetContentView(root);
        if (CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted)
            RequestPermissions([Manifest.Permission.Camera], CameraPermissionRequest);
    }

    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        StartCamera();
    }

    protected override void OnPause()
    {
        resumed = false;
        StopCamera();
        base.OnPause();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != CameraPermissionRequest) return;
        if (grantResults.Length == 0 || grantResults[0] != Permission.Granted) Finish();
        else StartCamera();
    }

    public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height) => StartCamera();
    public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) => UpdatePreviewTransform();
    public bool OnSurfaceTextureDestroyed(SurfaceTexture surface) { StopCamera(); return true; }
    public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }

    private bool IsCurrent(int token) => generation == token && resumed && !IsFinishing;

    private void StartCamera()
    {
        if (!resumed || opening || device is not null || IsFinishing || preview?.SurfaceTexture is not { } texture ||
            CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted) return;
        var token = ++generation;
        opening = true;
        try
        {
            var manager = GetSystemService(CameraService) as CameraManager ?? throw new InvalidOperationException("Camera manager unavailable.");
            var candidates = manager.GetCameraIdList()
                .Select(id => (Id: id, Characteristics: manager.GetCameraCharacteristics(id)))
                .OrderBy(x => ReadInt(x.Characteristics, CameraCharacteristics.LensFacing) == (int)LensFacing.Back ? 0 : 1);
            foreach (var candidate in candidates)
            {
                if (candidate.Characteristics.Get(CameraCharacteristics.ScalerStreamConfigurationMap) is not StreamConfigurationMap map)
                    continue;
                var yuv = map.GetOutputSizes((int)ImageFormatType.Yuv420888) ?? [];
                var textures = map.GetOutputSizes(Java.Lang.Class.FromType(typeof(SurfaceTexture))) ?? [];
                var common = yuv.Where(size => textures.Any(p => p.Width == size.Width && p.Height == size.Height))
                    .OrderBy(size => (long)size.Width * size.Height > 1280L * 720 ? 1 : 0)
                    .ThenBy(size => Math.Abs((long)size.Width * size.Height - 1280L * 720))
                    .FirstOrDefault();
                if (common is null) continue;
                bufferSize = common;
                sensorOrientation = ReadInt(candidate.Characteristics, CameraCharacteristics.SensorOrientation);
                frontFacing = ReadInt(candidate.Characteristics, CameraCharacteristics.LensFacing) == (int)LensFacing.Front;
                var focusModes = candidate.Characteristics.Get(CameraCharacteristics.ControlAfAvailableModes)?.ToArray<int>() ?? [];
                texture.SetDefaultBufferSize(common.Width, common.Height);
                previewSurface = new Surface(texture);
                reader = ImageReader.NewInstance(common.Width, common.Height, ImageFormatType.Yuv420888, 2);
                reader.SetOnImageAvailableListener(new FrameListener(this, token), cameraHandler);
                UpdatePreviewTransform();
                manager.OpenCamera(candidate.Id, new DeviceCallback(this, token, focusModes), cameraHandler);
                return;
            }
            throw new InvalidOperationException("No compatible camera output.");
        }
        catch { Fail(token); }
    }

    private static int ReadInt(CameraCharacteristics characteristics, CameraCharacteristics.Key? key) =>
        key is null ? 0 : (characteristics.Get(key) as Java.Lang.Integer)?.IntValue() ?? 0;

    private void UpdatePreviewTransform()
    {
        if (preview is not { Width: > 0, Height: > 0 } view || bufferSize is not { } size) return;
        var degrees = view.Display?.Rotation switch
        {
            SurfaceOrientation.Rotation90 => 90,
            SurfaceOrientation.Rotation180 => 180,
            SurfaceOrientation.Rotation270 => 270,
            _ => 0
        };
        var rotation = (sensorOrientation + (frontFacing ? degrees : -degrees) + 360) % 360;
        var rotated = rotation is 90 or 270;
        var scale = Math.Max(view.Width / (float)(rotated ? size.Height : size.Width),
                             view.Height / (float)(rotated ? size.Width : size.Height));
        using var transform = new Matrix();
        transform.SetTranslate(-view.Width / 2f, -view.Height / 2f);
        transform.PostScale(size.Width / (float)view.Width, size.Height / (float)view.Height);
        transform.PostRotate(rotation);
        transform.PostScale(frontFacing ? -scale : scale, scale);
        transform.PostTranslate(view.Width / 2f, view.Height / 2f);
        view.SetTransform(transform);
    }

    private void CameraOpened(CameraDevice camera, int token, int[] focusModes)
    {
        if (!IsCurrent(token)) { camera.Close(); return; }
        opening = false;
        device = camera;
        try
        {
            if (previewSurface is not { } first || reader?.Surface is not { } second)
                throw new InvalidOperationException("Camera surfaces unavailable.");
            var callback = new SessionCallback(this, token, focusModes);
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                var outputs = new List<OutputConfiguration> { new(first), new(second) };
                var executor = MainExecutor ?? throw new InvalidOperationException("Camera executor unavailable.");
                camera.CreateCaptureSession(new SessionConfiguration((int)SessionType.Regular, outputs, executor, callback));
            }
            else
            {
                // API 27 is still supported; SessionConfiguration starts at API 28.
#pragma warning disable CS0618
                camera.CreateCaptureSession(new List<Surface> { first, second }, callback, cameraHandler);
#pragma warning restore CS0618
            }
        }
        catch { Fail(token); }
    }

    private void SessionConfigured(CameraCaptureSession configured, int token, int[] focusModes)
    {
        if (!IsCurrent(token)) { configured.Close(); return; }
        session = configured;
        try
        {
            if (device is not { } camera || previewSurface is not { } first || reader?.Surface is not { } second)
                throw new InvalidOperationException("Camera surfaces unavailable.");
            using var request = camera.CreateCaptureRequest(CameraTemplate.Preview);
            request.AddTarget(first);
            request.AddTarget(second);
            var autoFocus = false;
            if (CaptureRequest.ControlAfMode is { } focusKey)
            {
                if (focusModes.Contains((int)ControlAFMode.ContinuousPicture))
                    request.Set(focusKey, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
                else if (focusModes.Contains((int)ControlAFMode.ContinuousVideo))
                    request.Set(focusKey, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousVideo));
                else if (focusModes.Contains((int)ControlAFMode.Auto))
                {
                    request.Set(focusKey, Java.Lang.Integer.ValueOf((int)ControlAFMode.Auto));
                    autoFocus = true;
                }
            }
            using var capture = request.Build();
            configured.SetRepeatingRequest(capture, null, cameraHandler);
            if (autoFocus && CaptureRequest.ControlAfTrigger is { } triggerKey)
            {
                request.Set(triggerKey, Java.Lang.Integer.ValueOf((int)ControlAFTrigger.Start));
                using var focusCapture = request.Build();
                configured.Capture(focusCapture, null, cameraHandler);
            }
        }
        catch { Fail(token); }
    }

    private void ReceiveFrame(ImageReader source, int token)
    {
        Image? image = null;
        try
        {
            if (!IsCurrent(token)) return;
            image = source.AcquireLatestImage();
            if (image is null || !IsCurrent(token) || Interlocked.CompareExchange(ref decoding, 1, 0) != 0) return;
            try
            {
                var width = image.Width;
                var height = image.Height;
                var plane = image.GetPlanes()?.FirstOrDefault() ?? throw new InvalidOperationException("Missing luminance plane.");
                var buffer = plane.Buffer ?? throw new InvalidOperationException("Missing luminance buffer.");
                var bytes = new byte[buffer.Remaining()];
                buffer.Get(bytes);
                var frame = QrLuminance.CopyPlane(bytes, width, height, plane.RowStride, plane.PixelStride);
                _ = Task.Run(() =>
                {
                    try
                    {
                        var result = Decode(frame, width, height);
                        if (!string.IsNullOrWhiteSpace(result?.Text)) RunOnUiThread(() =>
                        {
                            if (IsCurrent(token)) Complete(result.Text);
                        });
                    }
                    catch (ReaderException) { }
                    finally { Interlocked.Exchange(ref decoding, 0); }
                });
            }
            catch { Interlocked.Exchange(ref decoding, 0); }
        }
        catch (Java.Lang.IllegalStateException) { } // Reader may already be closing.
        catch (ObjectDisposedException) { }
        finally
        {
            try { image?.Close(); } catch (Java.Lang.Exception) { }
            image?.Dispose();
        }
    }

    private static ZXing.Result? Decode(byte[] frame, int width, int height)
    {
        var result = DecodeFrame(frame, width, height);
        if (result is not null) return result;
        var rotated = QrLuminance.RotateClockwise(frame, width, height);
        return DecodeFrame(rotated, height, width);
    }

    private static ZXing.Result? DecodeFrame(byte[] luminanceBytes, int width, int height)
    {
        try
        {
            var luminance = new PlanarYUVLuminanceSource(luminanceBytes, width, height, 0, 0, width, height, false);
            var bitmap = new BinaryBitmap(new HybridBinarizer(luminance));
            return new QRCodeReader().decode(bitmap, new Dictionary<DecodeHintType, object> { [DecodeHintType.TRY_HARDER] = true });
        }
        catch (ReaderException) { return null; }
    }

    private void Complete(string text)
    {
        StopCamera();
        SetResult(global::Android.App.Result.Ok, new Intent().PutExtra(ResultExtra, text));
        Finish();
    }

    private void Fail(int token)
    {
        if (generation != token) return;
        StopCamera();
        if (!IsFinishing) Finish();
    }

    private void StopCamera()
    {
        // All state changes/callbacks execute on the UI looper. Invalidate in-flight
        // open/session/frame callbacks before closing native resources.
        generation++;
        opening = false;
        var closingSession = session; session = null;
        var closingDevice = device; device = null;
        var closingReader = reader; reader = null;
        var closingSurface = previewSurface; previewSurface = null;
        bufferSize = null;
        try { closingSession?.Close(); } catch (Java.Lang.Exception) { }
        try { closingDevice?.Close(); } catch (Java.Lang.Exception) { }
        try { closingReader?.SetOnImageAvailableListener(null, null); } catch (Java.Lang.Exception) { }
        try { closingReader?.Close(); } catch (Java.Lang.Exception) { }
        try { closingSurface?.Release(); } catch (Java.Lang.Exception) { }
    }

    protected override void OnDestroy() { StopCamera(); base.OnDestroy(); }

    private sealed class DeviceCallback(QrScannerActivity owner, int token, int[] focusModes) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera) => owner.CameraOpened(camera, token, focusModes);
        public override void OnDisconnected(CameraDevice camera) { camera.Close(); owner.Fail(token); }
        public override void OnError(CameraDevice camera, CameraError error) { camera.Close(); owner.Fail(token); }
    }

    private sealed class SessionCallback(QrScannerActivity owner, int token, int[] focusModes) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => owner.SessionConfigured(session, token, focusModes);
        public override void OnConfigureFailed(CameraCaptureSession session) { session.Close(); owner.Fail(token); }
    }

    private sealed class FrameListener(QrScannerActivity owner, int token) : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        public void OnImageAvailable(ImageReader? reader) { if (reader is not null) owner.ReceiveFrame(reader, token); }
    }
}
