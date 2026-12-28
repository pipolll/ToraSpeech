using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Valve.VR;

namespace ToraSpeechOverlay;

public sealed class OpenVrOverlayHost : IDisposable
{
    private const string WorldOverlayKey = "toraspeech.overlay.world";
    private const string DashboardOverlayKey = "toraspeech.overlay.dashboard";
    private const string WristOverlayKey = "toraspeech.overlay.wrist";
    private const string LeftBeamOverlayKey = "toraspeech.overlay.beam.left";
    private const string RightBeamOverlayKey = "toraspeech.overlay.beam.right";
    private const string LeftDotOverlayKey = "toraspeech.overlay.dot.left";
    private const string RightDotOverlayKey = "toraspeech.overlay.dot.right";
    private const float PointerDotSurfaceOffsetMeters = 0.002f;

    private const float TriggerPressThreshold = 0.70f;
    private const float TriggerReleaseThreshold = 0.40f;
    private const float GrabPressThreshold = 0.65f;
    private const float GrabReleaseThreshold = 0.35f;

    private readonly OverlayPanelModel _model;
    private readonly OverlaySettings _settings;
    private readonly WristButtonRenderer _wristRenderer = new();
    private readonly LaserBeamRenderer _leftBeamRenderer = new(Color.FromArgb(56, 189, 248));
    private readonly LaserBeamRenderer _rightBeamRenderer = new(Color.FromArgb(251, 146, 60));
    private readonly PointerDotRenderer _leftDotRenderer = new(Color.FromArgb(56, 189, 248));
    private readonly PointerDotRenderer _rightDotRenderer = new(Color.FromArgb(251, 146, 60));
    private readonly ControllerShortcutDetector _shortcutDetector = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private D3D11TextureBridge? _textureBridge;
    private D3D11TextureBridge? _wristTextureBridge;
    private D3D11TextureBridge? _leftBeamTextureBridge;
    private D3D11TextureBridge? _rightBeamTextureBridge;
    private D3D11TextureBridge? _leftDotTextureBridge;
    private D3D11TextureBridge? _rightDotTextureBridge;

    private CVRSystem? _vrSystem;
    private CVROverlay? _vrOverlay;

    private ulong _worldHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _dashboardHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _dashboardThumbHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _wristHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _leftBeamHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _rightBeamHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _leftDotHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _rightDotHandle = OpenVR.k_ulOverlayHandleInvalid;

    private readonly TrackedDevicePose_t[] _poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];

    private bool _leftTriggerHeld;
    private bool _rightTriggerHeld;
    private bool _leftGrabHeld;
    private bool _rightGrabHeld;
    private bool _dashboardMouseHeld;
    private float _dashboardMouseX;
    private float _dashboardMouseY;
    private bool _textureUploadedOnce;
    private bool _dashboardWasVisible;
    private bool _thumbUploadedOnce;

    // World panel transform & Grab drag state
    private Vector3 _panelPosition = new(0f, 1.35f, -1.10f);
    private HmdMatrix34_t _worldTransform = new()
    {
        m0 = 1f, m5 = 1f, m10 = 1f, m3 = 0f, m7 = 1.35f, m11 = -1.10f,
    };
    private ETrackedControllerRole? _dragControllerRole;
    private float _dragDistance = 1.10f;
    private Vector3 _dragHitOffset = Vector3.Zero;

    // Per-frame device-relative laser beam & 3D pointer dot state
    private BeamVisualState _leftBeamState;
    private BeamVisualState _rightBeamState;
    private bool _leftBeamShown;
    private bool _rightBeamShown;
    private uint _leftBeamLastDevice = OpenVR.k_unTrackedDeviceIndexInvalid;
    private uint _rightBeamLastDevice = OpenVR.k_unTrackedDeviceIndexInvalid;
    private float _leftBeamLastLen;
    private float _rightBeamLastLen;
    private float _leftBeamLastPitch = float.NaN;
    private float _rightBeamLastPitch = float.NaN;
    private bool _beamsTextureUploaded;

    private DotVisualState _leftDotState;
    private DotVisualState _rightDotState;
    private bool _leftDotShown;
    private bool _rightDotShown;
    private float _leftDotLastWidth;
    private float _rightDotLastWidth;
    private bool _dotsTextureUploaded;

    // Cached HMD display timing for photon-time pose prediction
    private float _displayFrequencyHz = 90f;
    private float _secondsFromVsyncToPhotons = 0.011f;
    private bool _dashboardVisibleThisFrame;

    // Cached per-frame controller states (avoid duplicate OpenVR IPC calls per tick)
    private uint _leftControllerIdx = OpenVR.k_unTrackedDeviceIndexInvalid;
    private uint _rightControllerIdx = OpenVR.k_unTrackedDeviceIndexInvalid;
    private VRControllerState_t _leftControllerState;
    private VRControllerState_t _rightControllerState;
    private bool _leftControllerStateValid;
    private bool _rightControllerStateValid;

    // Wrist mini button state
    private bool _wristCurrentlyShown;
    private HmdMatrix34_t _wristWorldTransform;
    private bool _wristHovered;
    private bool _wristPrevTrigger;
    private bool _wristPressStartedOnWrist;
    private bool _wristTextureUploadedOnce;
    private uint _wristAttachedDevice = OpenVR.k_unTrackedDeviceIndexInvalid;
    private bool _wristTransformDirty = true;

    public bool IsConnected => _vrSystem != null && _vrOverlay != null;
    public bool WorldOverlayVisible => _settings.WorldOverlayVisible;
    public bool ForceShowCalibrationBeams { get; set; }
    public string LastError { get; private set; } = string.Empty;

    public int RecommendedFrameIntervalMs
    {
        get
        {
            if (!IsConnected)
            {
                return 16;
            }
            bool anyActiveSurface = WorldOverlayVisible ||
                                    _wristCurrentlyShown ||
                                    ForceShowCalibrationBeams ||
                                    _dashboardVisibleThisFrame;
            if (!anyActiveSurface)
            {
                return 20;
            }
            return Math.Clamp((int)MathF.Floor(1000f / Math.Clamp(_displayFrequencyHz, 60f, 144f)), 7, 11);
        }
    }

    public event Action? QuitRequested;
    public event Action<bool>? WorldVisibilityChanged;

    private readonly record struct BeamVisualState(bool Active, uint DeviceIndex, float LengthMeters);
    private readonly record struct DotVisualState(bool Active, Vector3 WorldHitPoint, bool IsPressed);

    public OpenVrOverlayHost(OverlayPanelModel model, OverlaySettings settings)
    {
        _model = model;
        _settings = settings;
        _model.RecenterRequested += () => RecenterInFrontOfHmd();
    }

    public static Vector3 ComputePointerDirection(HmdMatrix34_t m, float pitchDegrees)
    {
        float rad = pitchDegrees * (MathF.PI / 180f);
        float localY = MathF.Sin(rad);
        float localZ = -MathF.Cos(rad);

        var yAxis = new Vector3(m.m1, m.m5, m.m9);
        var zAxis = new Vector3(m.m2, m.m6, m.m10);
        var dir = yAxis * localY + zAxis * localZ;
        return dir.LengthSquared() < 1e-6f ? Vector3.Zero : Vector3.Normalize(dir);
    }

    public static bool IntersectRayWithQuad(
        Vector3 rayOrigin,
        Vector3 rayDir,
        HmdMatrix34_t quadTransform,
        float widthMeters,
        float heightMeters,
        float maxDistanceMeters,
        out float distance,
        out float u,
        out float v)
    {
        distance = 0f;
        u = 0f;
        v = 0f;

        if (widthMeters <= 1e-4f || heightMeters <= 1e-4f)
        {
            return false;
        }

        var center = new Vector3(quadTransform.m3, quadTransform.m7, quadTransform.m11);
        var xAxis = new Vector3(quadTransform.m0, quadTransform.m4, quadTransform.m8);
        var yAxis = new Vector3(quadTransform.m1, quadTransform.m5, quadTransform.m9);
        var normal = new Vector3(quadTransform.m2, quadTransform.m6, quadTransform.m10);

        float denom = Vector3.Dot(rayDir, normal);
        // Only intersect from the front side of the overlay
        if (denom >= -1e-5f)
        {
            return false;
        }

        distance = Vector3.Dot(center - rayOrigin, normal) / denom;
        if (distance < 0.02f || distance > maxDistanceMeters)
        {
            return false;
        }

        Vector3 hitPoint = rayOrigin + rayDir * distance;
        Vector3 rel = hitPoint - center;
        float localX = Vector3.Dot(rel, xAxis);
        float localY = Vector3.Dot(rel, yAxis);

        u = (localX / widthMeters) + 0.5f;
        v = (localY / heightMeters) + 0.5f;
        return u >= 0f && u <= 1f && v >= 0f && v <= 1f;
    }

    public static HmdMatrix34_t BuildControllerRelativeBeamTransform(float pitchDegrees, float lengthMeters)
    {
        float len = MathF.Max(0.02f, lengthMeters);
        float rad = pitchDegrees * (MathF.PI / 180f);
        float s = MathF.Sin(rad);
        float c = MathF.Cos(rad);

        // Local space of the controller:
        //   +X = controller right (1, 0, 0)
        //   +Y = ray direction    (0, sin(rad), -cos(rad)) -> matches ComputePointerDirection exactly
        //   +Z = Cross(+X, +Y)    (0, cos(rad),  sin(rad)) -> faces upward toward the user's eyes
        // Center is at ray_dir * (len / 2), so bottom (-len/2) = (0,0,0) and top (+len/2) = ray_dir * len.
        return new HmdMatrix34_t
        {
            m0 = 1f, m1 = 0f,  m2 = 0f, m3 = 0f,
            m4 = 0f, m5 = s,   m6 = c,  m7 = s * (len * 0.5f),
            m8 = 0f, m9 = -c,  m10 = s, m11 = -c * (len * 0.5f),
        };
    }

    public static HmdMatrix34_t BuildWristRelativeTransform(OverlaySettings settings)
    {
        bool isRight = string.Equals(settings.WristHand, "right", StringComparison.OrdinalIgnoreCase);
        float sign = isRight ? -1f : 1f;

        float tx = (settings.WristOffsetXCm / 100f) * sign;
        float ty = settings.WristOffsetYCm / 100f;
        float tz = settings.WristOffsetZCm / 100f;

        float pitchRad = settings.WristPitchDeg * (MathF.PI / 180f);
        float yawRad = (settings.WristYawDeg * sign) * (MathF.PI / 180f);
        float rollRad = (settings.WristRollDeg * sign) * (MathF.PI / 180f);

        var rot = Matrix4x4.CreateFromYawPitchRoll(yawRad, pitchRad, rollRad);
        return new HmdMatrix34_t
        {
            m0 = rot.M11, m1 = rot.M21, m2 = rot.M31, m3 = tx,
            m4 = rot.M12, m5 = rot.M22, m6 = rot.M32, m7 = ty,
            m8 = rot.M13, m9 = rot.M23, m10 = rot.M33, m11 = tz,
        };
    }

    public void ApplySettings()
    {
        _wristTransformDirty = true;
        if (_vrOverlay == null)
        {
            return;
        }

        if (_worldHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(_worldHandle, _settings.PanelWidthMeters);
        }

        if (_wristHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(_wristHandle, _settings.WristWidthCm / 100f);
            if (!_settings.WristButtonEnabled && _wristCurrentlyShown)
            {
                _vrOverlay.HideOverlay(_wristHandle);
                _wristCurrentlyShown = false;
                _wristHovered = false;
                _wristPressStartedOnWrist = false;
            }
        }
    }

    public bool TryConnect()
    {
        if (IsConnected)
        {
            return true;
        }

        try
        {
            EVRInitError initError = EVRInitError.None;
            _vrSystem = OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Overlay);
            if (initError != EVRInitError.None || _vrSystem == null)
            {
                LastError = initError.ToString();
                _model.SetSteamVrStatus(false, "SteamVR: 未接続", WorldOverlayVisible);
                return false;
            }

            _vrOverlay = OpenVR.Overlay;
            if (_vrOverlay == null)
            {
                LastError = "IVROverlay interface unavailable";
                ShutdownOpenVr();
                _model.SetSteamVrStatus(false, "SteamVR: Overlay API 未取得", WorldOverlayVisible);
                return false;
            }

            _textureBridge ??= new D3D11TextureBridge(OverlayPanelModel.PanelWidth, OverlayPanelModel.PanelHeight);
            _wristTextureBridge ??= new D3D11TextureBridge(WristButtonRenderer.Width, WristButtonRenderer.Height);
            _leftBeamTextureBridge ??= new D3D11TextureBridge(LaserBeamRenderer.Width, LaserBeamRenderer.Height);
            _rightBeamTextureBridge ??= new D3D11TextureBridge(LaserBeamRenderer.Width, LaserBeamRenderer.Height);
            _leftDotTextureBridge ??= new D3D11TextureBridge(PointerDotRenderer.Size, PointerDotRenderer.Size);
            _rightDotTextureBridge ??= new D3D11TextureBridge(PointerDotRenderer.Size, PointerDotRenderer.Size);

            QueryHmdDisplayTiming();
            CreateOverlays();
            RecenterInFrontOfHmd();

            LastError = string.Empty;
            _textureUploadedOnce = false;
            _thumbUploadedOnce = false;
            _wristTextureUploadedOnce = false;
            _beamsTextureUploaded = false;
            _dotsTextureUploaded = false;
            _dashboardWasVisible = false;
            _dashboardVisibleThisFrame = false;
            _wristTransformDirty = true;
            _shortcutDetector.Reset();

            _model.SetSteamVrStatus(
                true,
                WorldOverlayVisible ? "SteamVR: 接続済み（VR 表示中）" : "SteamVR: 接続済み（非表示）",
                WorldOverlayVisible);
            _model.SetLog("SteamVR に接続しました。");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            ShutdownOpenVr();
            _model.SetSteamVrStatus(false, "SteamVR: 接続待機中", WorldOverlayVisible);
            return false;
        }
    }

    private void CreateOverlays()
    {
        if (_vrOverlay == null)
        {
            return;
        }

        // All in-world overlays share default sort order (0) so natural 3D depth decides front/back.
        var worldErr = _vrOverlay.CreateOverlay(WorldOverlayKey, "ToraSpeech VR", ref _worldHandle);
        if (worldErr == EVROverlayError.None && _worldHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(_worldHandle, _settings.PanelWidthMeters);
            _vrOverlay.SetOverlayCurvature(_worldHandle, 0f);
            _vrOverlay.SetOverlayAlpha(_worldHandle, 0.96f);
            if (WorldOverlayVisible)
            {
                _vrOverlay.ShowOverlay(_worldHandle);
            }
        }

        var dashErr = _vrOverlay.CreateDashboardOverlay(
            DashboardOverlayKey,
            "ToraSpeech",
            ref _dashboardHandle,
            ref _dashboardThumbHandle);

        if (dashErr == EVROverlayError.None && _dashboardHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(_dashboardHandle, 2.3f);
            _vrOverlay.SetOverlayInputMethod(_dashboardHandle, VROverlayInputMethod.Mouse);
            var mouseScale = new HmdVector2_t
            {
                v0 = OverlayPanelModel.PanelWidth,
                v1 = OverlayPanelModel.PanelHeight,
            };
            _vrOverlay.SetOverlayMouseScale(_dashboardHandle, ref mouseScale);
        }

        var wristErr = _vrOverlay.CreateOverlay(WristOverlayKey, "ToraSpeech Wrist Toggle", ref _wristHandle);
        if (wristErr == EVROverlayError.None && _wristHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(_wristHandle, _settings.WristWidthCm / 100f);
            _vrOverlay.SetOverlayCurvature(_wristHandle, 0f);
            _vrOverlay.SetOverlayAlpha(_wristHandle, 0.96f);
            _wristCurrentlyShown = false;
        }

        CreateBeamOverlay(LeftBeamOverlayKey, "ToraSpeech Beam Left", ref _leftBeamHandle);
        CreateBeamOverlay(RightBeamOverlayKey, "ToraSpeech Beam Right", ref _rightBeamHandle);
        CreateDotOverlay(LeftDotOverlayKey, "ToraSpeech Dot Left", ref _leftDotHandle);
        CreateDotOverlay(RightDotOverlayKey, "ToraSpeech Dot Right", ref _rightDotHandle);
    }

    private void QueryHmdDisplayTiming()
    {
        _displayFrequencyHz = 90f;
        _secondsFromVsyncToPhotons = 0.011f;
        if (_vrSystem == null)
        {
            return;
        }

        var freqErr = ETrackedPropertyError.TrackedProp_Success;
        float freq = _vrSystem.GetFloatTrackedDeviceProperty(
            OpenVR.k_unTrackedDeviceIndex_Hmd,
            ETrackedDeviceProperty.Prop_DisplayFrequency_Float,
            ref freqErr);
        if (freqErr == ETrackedPropertyError.TrackedProp_Success && freq >= 60f && freq <= 180f)
        {
            _displayFrequencyHz = freq;
        }

        var photonErr = ETrackedPropertyError.TrackedProp_Success;
        float vsyncToPhotons = _vrSystem.GetFloatTrackedDeviceProperty(
            OpenVR.k_unTrackedDeviceIndex_Hmd,
            ETrackedDeviceProperty.Prop_SecondsFromVsyncToPhotons_Float,
            ref photonErr);
        if (photonErr == ETrackedPropertyError.TrackedProp_Success && vsyncToPhotons >= 0f && vsyncToPhotons <= 0.05f)
        {
            _secondsFromVsyncToPhotons = vsyncToPhotons;
        }
    }

    private float ComputePredictedPoseSeconds()
    {
        if (_vrSystem == null)
        {
            return 0f;
        }

        float secondsSinceLastVsync = 0f;
        ulong frameCounter = 0;
        if (!_vrSystem.GetTimeSinceLastVsync(ref secondsSinceLastVsync, ref frameCounter))
        {
            return _secondsFromVsyncToPhotons;
        }

        float frameDuration = 1f / Math.Clamp(_displayFrequencyHz, 60f, 180f);
        float predicted = frameDuration - secondsSinceLastVsync + _secondsFromVsyncToPhotons;
        return Math.Clamp(predicted, 0f, 0.05f);
    }

    private void CreateBeamOverlay(string key, string name, ref ulong handle)
    {
        if (_vrOverlay == null)
        {
            return;
        }

        var err = _vrOverlay.CreateOverlay(key, name, ref handle);
        if (err == EVROverlayError.None && handle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(handle, 1.0f);
            _vrOverlay.SetOverlayCurvature(handle, 0f);
            _vrOverlay.SetOverlayAlpha(handle, 0.92f);
            _vrOverlay.HideOverlay(handle);
        }
    }

    private void CreateDotOverlay(string key, string name, ref ulong handle)
    {
        if (_vrOverlay == null)
        {
            return;
        }

        var err = _vrOverlay.CreateOverlay(key, name, ref handle);
        if (err == EVROverlayError.None && handle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.SetOverlayWidthInMeters(handle, 0.022f);
            _vrOverlay.SetOverlayCurvature(handle, 0f);
            _vrOverlay.SetOverlayAlpha(handle, 0.98f);
            _vrOverlay.HideOverlay(handle);
        }
    }

    public static HmdMatrix34_t BuildPointerDotTransform(
        HmdMatrix34_t panelTransform,
        Vector3 worldHitPoint,
        float surfaceOffsetMeters = PointerDotSurfaceOffsetMeters)
    {
        var normal = new Vector3(panelTransform.m2, panelTransform.m6, panelTransform.m10);
        if (normal.LengthSquared() > 1e-6f)
        {
            normal = Vector3.Normalize(normal);
        }
        Vector3 pos = worldHitPoint + normal * surfaceOffsetMeters;
        return new HmdMatrix34_t
        {
            m0 = panelTransform.m0, m1 = panelTransform.m1, m2 = panelTransform.m2, m3 = pos.X,
            m4 = panelTransform.m4, m5 = panelTransform.m5, m6 = panelTransform.m6, m7 = pos.Y,
            m8 = panelTransform.m8, m9 = panelTransform.m9, m10 = panelTransform.m10, m11 = pos.Z,
        };
    }

    public void SetWorldOverlayVisible(bool visible, bool recenterWhenShown = false, bool notifyListener = false)
    {
        bool changed = _settings.WorldOverlayVisible != visible;
        _settings.WorldOverlayVisible = visible;

        if (_vrOverlay != null && _worldHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            if (visible)
            {
                if (recenterWhenShown)
                {
                    RecenterInFrontOfHmd();
                }
                _vrOverlay.ShowOverlay(_worldHandle);
                _textureUploadedOnce = false;
            }
            else
            {
                EndDrag();
                _vrOverlay.HideOverlay(_worldHandle);
                _model.ClearPointer(PointerSource.LeftLaser);
                _model.ClearPointer(PointerSource.RightLaser);
            }
        }

        if (IsConnected)
        {
            _model.SetSteamVrStatus(
                true,
                visible ? "SteamVR: 接続済み（VR 表示中）" : "SteamVR: 接続済み（非表示）",
                visible);
        }

        if (changed && notifyListener)
        {
            WorldVisibilityChanged?.Invoke(visible);
        }
    }

    public void RecenterInFrontOfHmd(float verticalOffsetMeters = -0.15f)
    {
        if (_vrSystem == null || _vrOverlay == null || _worldHandle == OpenVR.k_ulOverlayHandleInvalid)
        {
            return;
        }

        float distanceMeters = _settings.PanelDistanceMeters;
        _vrSystem.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, _poses);
        var hmdPose = _poses[OpenVR.k_unTrackedDeviceIndex_Hmd];

        HmdMatrix34_t transform;
        if (hmdPose.bPoseIsValid)
        {
            var m = hmdPose.mDeviceToAbsoluteTracking;
            var hmdPos = new Vector3(m.m3, m.m7, m.m11);

            var forward = new Vector3(-m.m2, 0f, -m.m10);
            forward = forward.LengthSquared() < 1e-5f
                ? new Vector3(0f, 0f, -1f)
                : Vector3.Normalize(forward);

            _panelPosition = hmdPos + forward * distanceMeters + new Vector3(0f, verticalOffsetMeters, 0f);
            transform = BuildFacingTransform(_panelPosition, hmdPos, horizontalOnly: true);
        }
        else
        {
            _panelPosition = new Vector3(0f, 1.35f, -distanceMeters);
            transform = new HmdMatrix34_t
            {
                m0 = 1f, m1 = 0f, m2 = 0f, m3 = _panelPosition.X,
                m4 = 0f, m5 = 1f, m6 = 0f, m7 = _panelPosition.Y,
                m8 = 0f, m9 = 0f, m10 = 1f, m11 = _panelPosition.Z,
            };
        }

        _worldTransform = transform;
        _vrOverlay.SetOverlayTransformAbsolute(
            _worldHandle,
            ETrackingUniverseOrigin.TrackingUniverseStanding,
            ref transform);
    }

    public static HmdMatrix34_t BuildFacingTransform(Vector3 panelPos, Vector3 viewerPos, bool horizontalOnly)
    {
        Vector3 toViewer = viewerPos - panelPos;
        if (horizontalOnly)
        {
            toViewer.Y = 0f;
        }

        Vector3 zAxis = toViewer.LengthSquared() < 1e-5f
            ? Vector3.UnitZ
            : Vector3.Normalize(toViewer);

        Vector3 xAxis = Vector3.Cross(Vector3.UnitY, zAxis);
        xAxis = xAxis.LengthSquared() < 1e-5f
            ? Vector3.UnitX
            : Vector3.Normalize(xAxis);

        Vector3 yAxis = Vector3.Normalize(Vector3.Cross(zAxis, xAxis));

        return new HmdMatrix34_t
        {
            m0 = xAxis.X, m1 = yAxis.X, m2 = zAxis.X, m3 = panelPos.X,
            m4 = xAxis.Y, m5 = yAxis.Y, m6 = zAxis.Y, m7 = panelPos.Y,
            m8 = xAxis.Z, m9 = yAxis.Z, m10 = zAxis.Z, m11 = panelPos.Z,
        };
    }

    public void PollInput()
    {
        if (!IsConnected || _vrSystem == null || _vrOverlay == null)
        {
            return;
        }

        try
        {
            PollSystemEvents();
            if (!IsConnected)
            {
                return;
            }

            float predictedSeconds = ComputePredictedPoseSeconds();
            _vrSystem.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, predictedSeconds, _poses);
            RefreshControllerStatesForFrame();

            _leftBeamState = default;
            _rightBeamState = default;
            _leftDotState = default;
            _rightDotState = default;

            PollControllerShortcuts();
            PollDashboardEvents();

            // 1. Update wrist switch visibility & pose first (without stealing rays)
            UpdateWristOverlayVisibilityAndPose(out ETrackedControllerRole wristPointerRole);

            // 2. Poll both controllers with equal priority between keyboard and wrist switch (nearest 3D hit wins)
            if (!WorldOverlayVisible)
            {
                EndDrag();
            }

            bool wristHoveredThisFrame = false;
            UpdateControllerInteraction(
                ETrackedControllerRole.LeftHand,
                PointerSource.LeftLaser,
                canHitWrist: _wristCurrentlyShown && wristPointerRole == ETrackedControllerRole.LeftHand,
                ref _leftTriggerHeld,
                ref _leftGrabHeld,
                ref _leftBeamState,
                ref _leftDotState,
                ref wristHoveredThisFrame);

            UpdateControllerInteraction(
                ETrackedControllerRole.RightHand,
                PointerSource.RightLaser,
                canHitWrist: _wristCurrentlyShown && wristPointerRole == ETrackedControllerRole.RightHand,
                ref _rightTriggerHeld,
                ref _rightGrabHeld,
                ref _rightBeamState,
                ref _rightDotState,
                ref wristHoveredThisFrame);

            if (!wristHoveredThisFrame)
            {
                _wristHovered = false;
                _wristPressStartedOnWrist = false;
            }

            if (ForceShowCalibrationBeams)
            {
                EnsureCalibrationBeam(ETrackedControllerRole.LeftHand, ref _leftBeamState);
                EnsureCalibrationBeam(ETrackedControllerRole.RightHand, ref _rightBeamState);
            }

            UpdateBeamOverlays();
            UpdateDotOverlays();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _model.SetLog($"SteamVR 入力エラー: {ex.Message}");
            Disconnect();
        }
    }

    private void EnsureCalibrationBeam(ETrackedControllerRole role, ref BeamVisualState state)
    {
        if (state.Active || _vrSystem == null)
        {
            return;
        }

        uint idx = _vrSystem.GetTrackedDeviceIndexForControllerRole(role);
        if (idx == OpenVR.k_unTrackedDeviceIndexInvalid ||
            idx >= _poses.Length ||
            !_poses[idx].bPoseIsValid ||
            !_poses[idx].bDeviceIsConnected)
        {
            return;
        }

        state = new BeamVisualState(true, idx, 1.4f);
    }

    private void RefreshControllerStatesForFrame()
    {
        _leftControllerIdx = OpenVR.k_unTrackedDeviceIndexInvalid;
        _rightControllerIdx = OpenVR.k_unTrackedDeviceIndexInvalid;
        _leftControllerStateValid = false;
        _rightControllerStateValid = false;
        if (_vrSystem == null)
        {
            return;
        }

        uint stateSize = (uint)Marshal.SizeOf<VRControllerState_t>();
        _leftControllerIdx = _vrSystem.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
        if (_leftControllerIdx != OpenVR.k_unTrackedDeviceIndexInvalid)
        {
            _leftControllerStateValid = _vrSystem.GetControllerState(_leftControllerIdx, ref _leftControllerState, stateSize);
        }

        _rightControllerIdx = _vrSystem.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
        if (_rightControllerIdx != OpenVR.k_unTrackedDeviceIndexInvalid)
        {
            _rightControllerStateValid = _vrSystem.GetControllerState(_rightControllerIdx, ref _rightControllerState, stateSize);
        }
    }

    private void UpdateBeamOverlays()
    {
        ApplySingleBeam(_leftBeamHandle, _leftBeamState, ref _leftBeamShown, ref _leftBeamLastDevice, ref _leftBeamLastLen, ref _leftBeamLastPitch);
        ApplySingleBeam(_rightBeamHandle, _rightBeamState, ref _rightBeamShown, ref _rightBeamLastDevice, ref _rightBeamLastLen, ref _rightBeamLastPitch);
    }

    private void ApplySingleBeam(
        ulong handle,
        BeamVisualState state,
        ref bool isShown,
        ref uint lastDevice,
        ref float lastLen,
        ref float lastPitch)
    {
        if (_vrOverlay == null || handle == OpenVR.k_ulOverlayHandleInvalid)
        {
            return;
        }

        if (!state.Active || state.DeviceIndex == OpenVR.k_unTrackedDeviceIndexInvalid)
        {
            if (isShown)
            {
                _vrOverlay.HideOverlay(handle);
                isShown = false;
            }
            return;
        }

        float len = MathF.Max(0.02f, state.LengthMeters);
        float pitch = _settings.PointerPitchDegrees;
        bool needUpdate = !isShown ||
                          lastDevice != state.DeviceIndex ||
                          MathF.Abs(lastLen - len) > 0.001f ||
                          MathF.Abs(lastPitch - pitch) > 0.01f;

        if (needUpdate)
        {
            var relTransform = BuildControllerRelativeBeamTransform(pitch, len);
            _vrOverlay.SetOverlayWidthInMeters(handle, len);
            _vrOverlay.SetOverlayTransformTrackedDeviceRelative(handle, state.DeviceIndex, ref relTransform);
            lastDevice = state.DeviceIndex;
            lastLen = len;
            lastPitch = pitch;
        }

        if (!isShown)
        {
            _vrOverlay.ShowOverlay(handle);
            isShown = true;
        }
    }

    private void UpdateDotOverlays()
    {
        ApplySingleDot(_leftDotHandle, _leftDotState, ref _leftDotShown, ref _leftDotLastWidth);
        ApplySingleDot(_rightDotHandle, _rightDotState, ref _rightDotShown, ref _rightDotLastWidth);
    }

    private void ApplySingleDot(ulong handle, DotVisualState state, ref bool isShown, ref float lastWidth)
    {
        if (_vrOverlay == null || handle == OpenVR.k_ulOverlayHandleInvalid)
        {
            return;
        }

        if (!state.Active)
        {
            if (isShown)
            {
                _vrOverlay.HideOverlay(handle);
                isShown = false;
            }
            return;
        }

        float baseDiameter = Math.Clamp(_settings.PanelWidthMeters * 0.025f, 0.016f, 0.030f);
        float width = state.IsPressed ? baseDiameter * 0.80f : baseDiameter;
        if (!isShown || MathF.Abs(lastWidth - width) > 0.0005f)
        {
            _vrOverlay.SetOverlayWidthInMeters(handle, width);
            lastWidth = width;
        }

        var dotTransform = BuildPointerDotTransform(_worldTransform, state.WorldHitPoint);
        _vrOverlay.SetOverlayTransformAbsolute(
            handle,
            ETrackingUniverseOrigin.TrackingUniverseStanding,
            ref dotTransform);

        if (!isShown)
        {
            _vrOverlay.ShowOverlay(handle);
            isShown = true;
        }
    }

    private void PollSystemEvents()
    {
        if (_vrSystem == null)
        {
            return;
        }

        var vrEvent = new VREvent_t();
        uint eventSize = (uint)Marshal.SizeOf<VREvent_t>();
        while (_vrSystem.PollNextEvent(ref vrEvent, eventSize))
        {
            if ((EVREventType)vrEvent.eventType == EVREventType.VREvent_Quit)
            {
                _model.SetLog("SteamVR 終了イベントを受信しました。");
                Disconnect();
                QuitRequested?.Invoke();
                return;
            }
        }
    }

    private void PollControllerShortcuts()
    {
        if (_vrSystem == null || string.Equals(_settings.ControllerToggleShortcut, "none", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        (bool leftPrimary, bool leftSecondary, bool leftGrip) = ExtractShortcutButtons(_leftControllerState, _leftControllerStateValid);
        (bool rightPrimary, bool rightSecondary, bool rightGrip) = ExtractShortcutButtons(_rightControllerState, _rightControllerStateValid);

        var snapshot = new ControllerButtonsSnapshot(
            leftPrimary,
            leftSecondary,
            leftGrip,
            rightPrimary,
            rightSecondary,
            rightGrip);

        if (_shortcutDetector.Update(_settings.ControllerToggleShortcut, snapshot, _clock.Elapsed.TotalSeconds))
        {
            bool nextVisible = !WorldOverlayVisible;
            SetWorldOverlayVisible(nextVisible, recenterWhenShown: nextVisible, notifyListener: true);
            _model.SetLog(nextVisible ? "コントローラー操作でパネルを表示しました。" : "コントローラー操作でパネルを非表示にしました。");

            uint hapticIdx = _settings.ControllerToggleShortcut.StartsWith("right_", StringComparison.OrdinalIgnoreCase)
                ? _rightControllerIdx
                : _leftControllerIdx;
            if (hapticIdx != OpenVR.k_unTrackedDeviceIndexInvalid)
            {
                _vrSystem.TriggerHapticPulse(hapticIdx, 0, 1800);
            }
        }
    }

    private static (bool primaryPressed, bool secondaryPressed, bool gripPressed) ExtractShortcutButtons(
        VRControllerState_t state,
        bool valid)
    {
        if (!valid)
        {
            return (false, false, false);
        }

        ulong primaryBit = 1UL << (int)EVRButtonId.k_EButton_A;
        ulong secondaryBit = 1UL << (int)EVRButtonId.k_EButton_ApplicationMenu;
        ulong gripBit = 1UL << (int)EVRButtonId.k_EButton_Grip;

        bool primary = (state.ulButtonPressed & primaryBit) != 0;
        bool secondary = (state.ulButtonPressed & secondaryBit) != 0;
        bool grip = (state.ulButtonPressed & gripBit) != 0 || state.rAxis2.x >= GrabPressThreshold;
        return (primary, secondary, grip);
    }

    private void UpdateWristOverlayVisibilityAndPose(out ETrackedControllerRole pointerRole)
    {
        bool attachRight = string.Equals(_settings.WristHand, "right", StringComparison.OrdinalIgnoreCase);
        var attachRole = attachRight ? ETrackedControllerRole.RightHand : ETrackedControllerRole.LeftHand;
        pointerRole = attachRight ? ETrackedControllerRole.LeftHand : ETrackedControllerRole.RightHand;

        if (_vrSystem == null || _vrOverlay == null || _wristHandle == OpenVR.k_ulOverlayHandleInvalid)
        {
            _wristCurrentlyShown = false;
            return;
        }

        if (!_settings.WristButtonEnabled)
        {
            if (_wristCurrentlyShown)
            {
                _vrOverlay.HideOverlay(_wristHandle);
                _wristCurrentlyShown = false;
            }
            return;
        }

        uint attachIdx = _vrSystem.GetTrackedDeviceIndexForControllerRole(attachRole);
        if (attachIdx == OpenVR.k_unTrackedDeviceIndexInvalid ||
            attachIdx >= _poses.Length ||
            !_poses[attachIdx].bPoseIsValid ||
            !_poses[attachIdx].bDeviceIsConnected)
        {
            if (_wristCurrentlyShown)
            {
                _vrOverlay.HideOverlay(_wristHandle);
                _wristCurrentlyShown = false;
            }
            return;
        }

        var rel = BuildWristRelativeTransform(_settings);
        if (_wristTransformDirty || _wristAttachedDevice != attachIdx)
        {
            _vrOverlay.SetOverlayTransformTrackedDeviceRelative(_wristHandle, attachIdx, ref rel);
            _vrOverlay.SetOverlayWidthInMeters(_wristHandle, _settings.WristWidthCm / 100f);
            _wristAttachedDevice = attachIdx;
            _wristTransformDirty = false;
        }

        var ctrlMat = ToMatrix4x4(_poses[attachIdx].mDeviceToAbsoluteTracking);
        var relMat = ToMatrix4x4(rel);
        var worldMat = relMat * ctrlMat;
        _wristWorldTransform = FromMatrix4x4(worldMat);

        bool shouldShow = true;
        if (_settings.WristLookAtOnly)
        {
            var hmdPose = _poses[OpenVR.k_unTrackedDeviceIndex_Hmd];
            if (hmdPose.bPoseIsValid)
            {
                var wristWorldPos = new Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
                var wristNormal = Vector3.Normalize(new Vector3(worldMat.M31, worldMat.M32, worldMat.M33));
                var hmdPos = new Vector3(
                    hmdPose.mDeviceToAbsoluteTracking.m3,
                    hmdPose.mDeviceToAbsoluteTracking.m7,
                    hmdPose.mDeviceToAbsoluteTracking.m11);

                Vector3 toHmd = hmdPos - wristWorldPos;
                if (toHmd.LengthSquared() > 1e-5f)
                {
                    float dot = Vector3.Dot(wristNormal, Vector3.Normalize(toHmd));
                    float threshold = _wristCurrentlyShown ? 0.30f : 0.45f;
                    shouldShow = dot >= threshold;
                }
            }
        }

        if (shouldShow != _wristCurrentlyShown)
        {
            if (shouldShow)
            {
                _vrOverlay.ShowOverlay(_wristHandle);
                _wristTextureUploadedOnce = false;
            }
            else
            {
                _vrOverlay.HideOverlay(_wristHandle);
                _wristHovered = false;
                _wristPressStartedOnWrist = false;
            }
            _wristCurrentlyShown = shouldShow;
        }
    }

    private static Matrix4x4 ToMatrix4x4(HmdMatrix34_t m)
    {
        return new Matrix4x4(
            m.m0, m.m4, m.m8, 0f,
            m.m1, m.m5, m.m9, 0f,
            m.m2, m.m6, m.m10, 0f,
            m.m3, m.m7, m.m11, 1f);
    }

    private static HmdMatrix34_t FromMatrix4x4(Matrix4x4 m)
    {
        return new HmdMatrix34_t
        {
            m0 = m.M11, m1 = m.M21, m2 = m.M31, m3 = m.M41,
            m4 = m.M12, m5 = m.M22, m6 = m.M32, m7 = m.M42,
            m8 = m.M13, m9 = m.M23, m10 = m.M33, m11 = m.M43,
        };
    }

    private void PollDashboardEvents()
    {
        if (_vrOverlay == null || _dashboardHandle == OpenVR.k_ulOverlayHandleInvalid)
        {
            _dashboardVisibleThisFrame = false;
            return;
        }

        bool dashVisible = _vrOverlay.IsOverlayVisible(_dashboardHandle);
        _dashboardVisibleThisFrame = dashVisible;
        if (!dashVisible)
        {
            _dashboardMouseHeld = false;
            _model.ClearPointer(PointerSource.DashboardLaser);
            return;
        }

        var vrEvent = new VREvent_t();
        uint eventSize = (uint)Marshal.SizeOf<VREvent_t>();
        while (_vrOverlay.PollNextOverlayEvent(_dashboardHandle, ref vrEvent, eventSize))
        {
            var type = (EVREventType)vrEvent.eventType;
            switch (type)
            {
                case EVREventType.VREvent_MouseMove:
                    _dashboardMouseX = vrEvent.data.mouse.x;
                    _dashboardMouseY = OverlayPanelModel.PanelHeight - vrEvent.data.mouse.y;
                    _model.UpdatePointer(PointerSource.DashboardLaser, true, _dashboardMouseX, _dashboardMouseY, _dashboardMouseHeld);
                    break;

                case EVREventType.VREvent_MouseButtonDown:
                    _dashboardMouseX = vrEvent.data.mouse.x;
                    _dashboardMouseY = OverlayPanelModel.PanelHeight - vrEvent.data.mouse.y;
                    _dashboardMouseHeld = true;
                    _model.UpdatePointer(PointerSource.DashboardLaser, true, _dashboardMouseX, _dashboardMouseY, true);
                    break;

                case EVREventType.VREvent_MouseButtonUp:
                    _dashboardMouseX = vrEvent.data.mouse.x;
                    _dashboardMouseY = OverlayPanelModel.PanelHeight - vrEvent.data.mouse.y;
                    _dashboardMouseHeld = false;
                    _model.UpdatePointer(PointerSource.DashboardLaser, true, _dashboardMouseX, _dashboardMouseY, false);
                    break;

                case EVREventType.VREvent_FocusLeave:
                    _dashboardMouseHeld = false;
                    _model.ClearPointer(PointerSource.DashboardLaser);
                    break;
            }
        }
    }

    private void UpdateControllerInteraction(
        ETrackedControllerRole role,
        PointerSource pointerSource,
        bool canHitWrist,
        ref bool triggerHeld,
        ref bool grabHeld,
        ref BeamVisualState beamState,
        ref DotVisualState dotState,
        ref bool wristHoveredThisFrame)
    {
        if (_vrSystem == null || _vrOverlay == null)
        {
            return;
        }

        uint deviceIndex = role == ETrackedControllerRole.LeftHand ? _leftControllerIdx : _rightControllerIdx;
        if (deviceIndex == OpenVR.k_unTrackedDeviceIndexInvalid || deviceIndex >= _poses.Length)
        {
            if (_dragControllerRole == role)
            {
                EndDrag();
            }
            triggerHeld = false;
            grabHeld = false;
            _model.ClearPointer(pointerSource);
            return;
        }

        var pose = _poses[deviceIndex];
        if (!pose.bPoseIsValid || !pose.bDeviceIsConnected)
        {
            if (_dragControllerRole == role)
            {
                EndDrag();
            }
            triggerHeld = false;
            grabHeld = false;
            _model.ClearPointer(pointerSource);
            return;
        }

        var m = pose.mDeviceToAbsoluteTracking;
        var origin = new Vector3(m.m3, m.m7, m.m11);
        var dir = ComputePointerDirection(m, _settings.PointerPitchDegrees);
        if (dir == Vector3.Zero)
        {
            triggerHeld = false;
            grabHeld = false;
            _model.ClearPointer(pointerSource);
            return;
        }

        bool isLeft = role == ETrackedControllerRole.LeftHand;
        bool newTriggerHeld = ExtractTriggerAndGrab(
            isLeft ? _leftControllerState : _rightControllerState,
            isLeft ? _leftControllerStateValid : _rightControllerStateValid,
            triggerHeld,
            grabHeld,
            out bool newGrabHeld,
            out float stickY);

        // Continue active Grab drag smoothly while grip is held
        if (_dragControllerRole == role)
        {
            if (!newGrabHeld)
            {
                EndDrag();
                grabHeld = false;
            }
            else
            {
                UpdateActiveDrag(origin, dir, stickY);
                beamState = new BeamVisualState(true, deviceIndex, _dragDistance);
                grabHeld = true;
            }
            triggerHeld = newTriggerHeld;
            return;
        }

        // Strict 3D quad raycast for both main keyboard and wrist switch (strictly within [0..1] UV bounds, equal priority: nearest wins)
        float mainW = _settings.PanelWidthMeters;
        float mainH = mainW * ((float)OverlayPanelModel.PanelHeight / OverlayPanelModel.PanelWidth);
        float mainDist = 0f;
        float mainU = 0f;
        float mainV = 0f;
        bool mainHit = WorldOverlayVisible &&
                       _worldHandle != OpenVR.k_ulOverlayHandleInvalid &&
                       IntersectRayWithQuad(origin, dir, _worldTransform, mainW, mainH, 4.0f, out mainDist, out mainU, out mainV);

        float wristW = _settings.WristWidthCm / 100f;
        float wristH = wristW * ((float)WristButtonRenderer.Height / WristButtonRenderer.Width);
        float wristDist = 0f;
        bool wristHit = canHitWrist &&
                        _wristHandle != OpenVR.k_ulOverlayHandleInvalid &&
                        IntersectRayWithQuad(origin, dir, _wristWorldTransform, wristW, wristH, 2.5f, out wristDist, out _, out _);

        bool chooseWrist = wristHit && (!mainHit || wristDist <= mainDist);

        if (chooseWrist)
        {
            _model.ClearPointer(pointerSource);
            beamState = new BeamVisualState(true, deviceIndex, wristDist);
            wristHoveredThisFrame = true;
            _wristHovered = true;

            if (!_wristPrevTrigger && newTriggerHeld)
            {
                _wristPressStartedOnWrist = true;
            }
            else if (_wristPrevTrigger && !newTriggerHeld && _wristPressStartedOnWrist)
            {
                _wristPressStartedOnWrist = false;
                bool nextVisible = !WorldOverlayVisible;
                SetWorldOverlayVisible(nextVisible, recenterWhenShown: nextVisible, notifyListener: true);
                _model.SetLog(nextVisible ? "手首スイッチでパネルを表示しました。" : "手首スイッチでパネルを非表示にしました。");
                _vrSystem.TriggerHapticPulse(deviceIndex, 0, 1800);
            }

            _wristPrevTrigger = newTriggerHeld;
            triggerHeld = newTriggerHeld;
            grabHeld = newGrabHeld;
            return;
        }

        if (canHitWrist)
        {
            _wristPrevTrigger = newTriggerHeld;
        }

        if (!mainHit)
        {
            triggerHeld = newTriggerHeld;
            grabHeld = newGrabHeld;
            _model.ClearPointer(pointerSource);
            return;
        }

        Vector3 hitPoint = origin + dir * mainDist;
        beamState = new BeamVisualState(true, deviceIndex, MathF.Max(0.02f, mainDist - PointerDotSurfaceOffsetMeters));

        // Start panel drag on Grab press while aiming anywhere at the panel
        if (!grabHeld && newGrabHeld && _dragControllerRole == null)
        {
            _dragControllerRole = role;
            _dragDistance = Math.Clamp(mainDist, 0.45f, 2.5f);
            Vector3 offset = _panelPosition - hitPoint;
            _dragHitOffset = offset.Length() <= 1.25f ? offset : Vector3.Zero;
            _model.SetDraggingPanel(true);
            _model.ClearPointer(PointerSource.Mouse);
            _model.ClearPointer(pointerSource);
            _vrSystem.TriggerHapticPulse(deviceIndex, 0, 1200);
            grabHeld = true;
            triggerHeld = newTriggerHeld;
            return;
        }

        grabHeld = newGrabHeld;
        triggerHeld = newTriggerHeld;

        if (_dragControllerRole != null)
        {
            return;
        }

        dotState = new DotVisualState(true, hitPoint, newTriggerHeld);

        float px = mainU * OverlayPanelModel.PanelWidth;
        float py = (1f - mainV) * OverlayPanelModel.PanelHeight;

        bool activated = _model.UpdatePointer(pointerSource, true, px, py, newTriggerHeld);
        if (activated)
        {
            _vrSystem.TriggerHapticPulse(deviceIndex, 0, 1400);
        }
    }

    private void UpdateActiveDrag(Vector3 controllerOrigin, Vector3 pointerDir, float stickY)
    {
        if (MathF.Abs(stickY) > 0.20f)
        {
            _dragDistance = Math.Clamp(_dragDistance + stickY * 0.024f, 0.45f, 2.5f);
        }

        Vector3 grabPoint = controllerOrigin + pointerDir * _dragDistance;
        _panelPosition = grabPoint + _dragHitOffset;

        if (_vrOverlay != null && _worldHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            var hmdPose = _poses[OpenVR.k_unTrackedDeviceIndex_Hmd];
            Vector3 viewerPos = hmdPose.bPoseIsValid
                ? new Vector3(
                    hmdPose.mDeviceToAbsoluteTracking.m3,
                    hmdPose.mDeviceToAbsoluteTracking.m7,
                    hmdPose.mDeviceToAbsoluteTracking.m11)
                : controllerOrigin;

            var transform = BuildFacingTransform(_panelPosition, viewerPos, horizontalOnly: false);
            _worldTransform = transform;
            _vrOverlay.SetOverlayTransformAbsolute(
                _worldHandle,
                ETrackingUniverseOrigin.TrackingUniverseStanding,
                ref transform);
        }
    }

    private void EndDrag()
    {
        if (_dragControllerRole != null)
        {
            _dragControllerRole = null;
            _model.SetDraggingPanel(false);
        }
    }

    private static bool ExtractTriggerAndGrab(
        VRControllerState_t state,
        bool valid,
        bool previousTrigger,
        bool previousGrab,
        out bool grabHeld,
        out float stickY)
    {
        grabHeld = false;
        stickY = 0f;
        if (!valid)
        {
            return false;
        }

        stickY = state.rAxis0.y;

        ulong gripBit = 1UL << (int)EVRButtonId.k_EButton_Grip;
        bool digitalGrip = (state.ulButtonPressed & gripBit) != 0;
        float analogGrip = state.rAxis2.x;
        grabHeld = digitalGrip || (previousGrab
            ? analogGrip >= GrabReleaseThreshold
            : analogGrip >= GrabPressThreshold);

        ulong triggerBit = 1UL << (int)EVRButtonId.k_EButton_SteamVR_Trigger;
        if ((state.ulButtonPressed & triggerBit) != 0)
        {
            return true;
        }

        float analogTrigger = state.rAxis1.x;
        return previousTrigger
            ? analogTrigger >= TriggerReleaseThreshold
            : analogTrigger >= TriggerPressThreshold;
    }

    public void SubmitTextureIfNeeded(Bitmap bitmap, bool bitmapUpdated)
    {
        if (!IsConnected || _vrOverlay == null || _textureBridge == null)
        {
            return;
        }

        try
        {
            if (!_beamsTextureUploaded &&
                _leftBeamTextureBridge != null &&
                _rightBeamTextureBridge != null &&
                _leftBeamHandle != OpenVR.k_ulOverlayHandleInvalid &&
                _rightBeamHandle != OpenVR.k_ulOverlayHandleInvalid)
            {
                _leftBeamTextureBridge.UploadBitmap(_leftBeamRenderer.Canvas);
                var leftTex = new Texture_t
                {
                    handle = _leftBeamTextureBridge.TexturePointer,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Auto,
                };
                _vrOverlay.SetOverlayTexture(_leftBeamHandle, ref leftTex);

                _rightBeamTextureBridge.UploadBitmap(_rightBeamRenderer.Canvas);
                var rightTex = new Texture_t
                {
                    handle = _rightBeamTextureBridge.TexturePointer,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Auto,
                };
                _vrOverlay.SetOverlayTexture(_rightBeamHandle, ref rightTex);

                _beamsTextureUploaded = true;
            }

            if (!_dotsTextureUploaded &&
                _leftDotTextureBridge != null &&
                _rightDotTextureBridge != null &&
                _leftDotHandle != OpenVR.k_ulOverlayHandleInvalid &&
                _rightDotHandle != OpenVR.k_ulOverlayHandleInvalid)
            {
                _leftDotTextureBridge.UploadBitmap(_leftDotRenderer.Canvas);
                var leftDotTex = new Texture_t
                {
                    handle = _leftDotTextureBridge.TexturePointer,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Auto,
                };
                _vrOverlay.SetOverlayTexture(_leftDotHandle, ref leftDotTex);

                _rightDotTextureBridge.UploadBitmap(_rightDotRenderer.Canvas);
                var rightDotTex = new Texture_t
                {
                    handle = _rightDotTextureBridge.TexturePointer,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Auto,
                };
                _vrOverlay.SetOverlayTexture(_rightDotHandle, ref rightDotTex);

                _dotsTextureUploaded = true;
            }

            bool dashVisible = _dashboardVisibleThisFrame;
            bool dashJustShown = dashVisible && !_dashboardWasVisible;
            _dashboardWasVisible = dashVisible;

            if (bitmapUpdated || !_textureUploadedOnce || dashJustShown || !_thumbUploadedOnce)
            {
                _textureBridge.UploadBitmap(bitmap);

                var texture = new Texture_t
                {
                    handle = _textureBridge.TexturePointer,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Auto,
                };

                if (WorldOverlayVisible && _worldHandle != OpenVR.k_ulOverlayHandleInvalid)
                {
                    _vrOverlay.SetOverlayTexture(_worldHandle, ref texture);
                }

                if (dashVisible)
                {
                    _vrOverlay.SetOverlayTexture(_dashboardHandle, ref texture);
                }

                if (!_thumbUploadedOnce && _dashboardThumbHandle != OpenVR.k_ulOverlayHandleInvalid)
                {
                    _vrOverlay.SetOverlayTexture(_dashboardThumbHandle, ref texture);
                    _thumbUploadedOnce = true;
                }

                _textureUploadedOnce = true;
            }

            if (_wristCurrentlyShown && _wristTextureBridge != null && _wristHandle != OpenVR.k_ulOverlayHandleInvalid)
            {
                bool wristUpdated = _wristRenderer.RenderIfChanged(WorldOverlayVisible, _wristHovered, _wristPressStartedOnWrist);
                if (wristUpdated || !_wristTextureUploadedOnce)
                {
                    _wristTextureBridge.UploadBitmap(_wristRenderer.Canvas);
                    var wristTex = new Texture_t
                    {
                        handle = _wristTextureBridge.TexturePointer,
                        eType = ETextureType.DirectX,
                        eColorSpace = EColorSpace.Auto,
                    };
                    _vrOverlay.SetOverlayTexture(_wristHandle, ref wristTex);
                    _wristTextureUploadedOnce = true;
                }
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _model.SetLog($"SteamVR 描画転送エラー: {ex.Message}");
            Disconnect();
        }
    }

    public void Disconnect()
    {
        EndDrag();
        ShutdownOpenVr();
        _model.SetSteamVrStatus(false, "SteamVR: 未接続", WorldOverlayVisible);
    }

    private void ShutdownOpenVr()
    {
        if (_vrOverlay != null)
        {
            DestroyIfValid(ref _worldHandle);
            DestroyIfValid(ref _dashboardHandle);
            DestroyIfValid(ref _dashboardThumbHandle);
            DestroyIfValid(ref _wristHandle);
            DestroyIfValid(ref _leftBeamHandle);
            DestroyIfValid(ref _rightBeamHandle);
            DestroyIfValid(ref _leftDotHandle);
            DestroyIfValid(ref _rightDotHandle);
        }

        _wristCurrentlyShown = false;
        _leftBeamShown = false;
        _rightBeamShown = false;
        _leftBeamLastDevice = OpenVR.k_unTrackedDeviceIndexInvalid;
        _rightBeamLastDevice = OpenVR.k_unTrackedDeviceIndexInvalid;
        _leftBeamLastLen = 0f;
        _rightBeamLastLen = 0f;
        _leftBeamLastPitch = float.NaN;
        _rightBeamLastPitch = float.NaN;
        _beamsTextureUploaded = false;
        _leftDotShown = false;
        _rightDotShown = false;
        _leftDotLastWidth = 0f;
        _rightDotLastWidth = 0f;
        _dotsTextureUploaded = false;
        _dashboardVisibleThisFrame = false;
        _wristAttachedDevice = OpenVR.k_unTrackedDeviceIndexInvalid;

        if (_vrSystem != null)
        {
            OpenVR.Shutdown();
            _vrSystem = null;
            _vrOverlay = null;
        }
    }

    private void DestroyIfValid(ref ulong handle)
    {
        if (_vrOverlay != null && handle != OpenVR.k_ulOverlayHandleInvalid)
        {
            _vrOverlay.DestroyOverlay(handle);
            handle = OpenVR.k_ulOverlayHandleInvalid;
        }
    }

    public void Dispose()
    {
        ShutdownOpenVr();
        _textureBridge?.Dispose();
        _textureBridge = null;
        _wristTextureBridge?.Dispose();
        _wristTextureBridge = null;
        _leftBeamTextureBridge?.Dispose();
        _leftBeamTextureBridge = null;
        _rightBeamTextureBridge?.Dispose();
        _rightBeamTextureBridge = null;
        _leftDotTextureBridge?.Dispose();
        _leftDotTextureBridge = null;
        _rightDotTextureBridge?.Dispose();
        _rightDotTextureBridge = null;
        _wristRenderer.Dispose();
        _leftBeamRenderer.Dispose();
        _rightBeamRenderer.Dispose();
        _leftDotRenderer.Dispose();
        _rightDotRenderer.Dispose();
    }
}
