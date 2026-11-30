using Core.Map;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Input;

namespace RimClone.Render.Stride;

/// <summary>
/// Stride input adapter for RimClone's existing RTS/orbit camera behavior.
/// Shift+RMB orbits, MMB pans, Shift+MMB adjusts speed, wheel zooms, WASD moves.
/// </summary>
public sealed class StrideOrbitCameraController : SyncScript
{
    private const float FovDegrees = 45f;
    private const float BaseRotationSensitivity = 0.0012f;
    private const float RotationSmoothTime = 0.035f;
    private const float MovementSmoothTime = 0.11f;
    private const float ZoomSmoothTime = 0.12f;
    private const float MinimumPitch = 0.08f;
    private const float RtsMinimumPitch = 0.42f;
    private const float RtsMaximumPitch = 1.48f;
    private const float TopDownPitch = 1.565f;

    public SparseVoxelField Field = null!;
    public StrideViewerSettings Settings = null!;
    public StrideLegacyViewerUi Ui = null!;

    private CameraComponent _camera = null!;
    private Vector3 _topDownTarget;
    private Vector3 _target;
    private Vector3 _desiredTarget;
    private Vector3 _targetVelocity;
    private float _yaw;
    private float _desiredYaw;
    private float _yawVelocity;
    private float _pitch = TopDownPitch;
    private float _desiredPitch = TopDownPitch;
    private float _pitchVelocity;
    private float _distance;
    private float _desiredDistance;
    private float _distanceVelocity;
    private float _minimumDistance = 2f;
    private float _maximumDistance;
    private int _viewportWidth;
    private int _viewportHeight;
    private bool _fitViewActive = true;
    private bool _ignoreFirstMouseDelta;
    private float _interactiveSpeedMultiplier = 1f;
    private StrideCameraMode _mode;
    private MouseMode _mouseMode;

    private enum MouseMode : byte { None, Orbit, Pan, SpeedAdjust }

    public float CurrentMovementSpeedMetersPerSecond =>
        Math.Clamp(_desiredDistance * 0.10f, 1.5f, 180f) *
        Settings.CameraMoveSpeed * _interactiveSpeedMultiplier;

    public override void Start()
    {
        ArgumentNullException.ThrowIfNull(Field);
        ArgumentNullException.ThrowIfNull(Settings);
        _camera = Entity.Get<CameraComponent>();
        _camera.VerticalFieldOfView = FovDegrees;
        _camera.NearClipPlane = 0.1f;
        _camera.FarClipPlane = 10000f;
        _camera.UseCustomViewMatrix = true;

        int width = Math.Max(1, Game.Window.ClientBounds.Width);
        int height = Math.Max(1, Game.Window.ClientBounds.Height);
        _viewportWidth = width;
        _viewportHeight = height;

        float voxel = SparseVoxelField.VoxelSizeMeters;
        float centerX = Field.Width * voxel * 0.5f;
        float centerZ = Field.Depth * voxel * 0.5f;
        float focusHeight = FindSurfaceHeight(Field, Field.Width / 2, Field.Depth / 2);
        _topDownTarget = new Vector3(centerX, focusHeight, centerZ);
        _target = _desiredTarget = _topDownTarget;

        // The current Stride host builds a 13x13 page window, not the whole
        // 2.3 km map. Fit the camera to that active window while keeping the
        // original camera's fit/zoom behavior.
        float visibleSpan = SparseVoxelFieldFactory.PageSpanSamples *
            SparseVoxelField.VoxelSizeMeters * 13f;
        _maximumDistance = Math.Max(Field.Width, Field.Depth) * voxel * 3.5f;
        _distance = CalculateFitDistance(visibleSpan, visibleSpan, width, height);
        _desiredDistance = _distance;
        _mode = Settings.CameraMode;
        ApplyCamera();
    }

    public override void Update()
    {
        int width = Math.Max(1, Game.Window.ClientBounds.Width);
        int height = Math.Max(1, Game.Window.ClientBounds.Height);
        if (width != _viewportWidth || height != _viewportHeight)
        {
            _viewportWidth = width;
            _viewportHeight = height;
            if (_fitViewActive)
            {
                float span = SparseVoxelFieldFactory.PageSpanSamples *
                    SparseVoxelField.VoxelSizeMeters * 13f;
                _desiredDistance = CalculateFitDistance(span, span, width, height);
                _distance = _desiredDistance;
                _distanceVelocity = 0f;
            }
        }

        if (_mode != Settings.CameraMode)
            SetMode(Settings.CameraMode);

        float dt = Math.Clamp((float)Game.UpdateTime.Elapsed.TotalSeconds, 0f, 0.05f);
        if (dt <= 0f)
            return;

        if (Ui.IsMenuOpen)
        {
            ReleaseMouse();
        }
        else
        {
            UpdateMouseMode();
            UpdateMouseInput();
            if (!Ui.IsPointerOverLayerPanel)
                UpdateZoomInput(Input.MouseWheelDelta);
            else
                ReleaseMouse();

            UpdateKeyboardInput(dt);
        }

        _target = SmoothDamp(_target, _desiredTarget, ref _targetVelocity, MovementSmoothTime, dt);
        _yaw = SmoothDamp(_yaw, _desiredYaw, ref _yawVelocity, RotationSmoothTime, dt);
        _pitch = SmoothDamp(_pitch, _desiredPitch, ref _pitchVelocity, RotationSmoothTime, dt);
        _distance = SmoothDamp(_distance, _desiredDistance, ref _distanceVelocity, ZoomSmoothTime, dt);
        ApplyCamera();
    }

    private void UpdateMouseMode()
    {
        bool shift = IsShiftDown();
        if (_mouseMode == MouseMode.None)
        {
            if (Input.IsMouseButtonDown(MouseButton.Right) && shift)
            {
                _mouseMode = MouseMode.Orbit;
                _ignoreFirstMouseDelta = true;
                Input.LockMousePosition(forceCenter: true);
            }
            else if (Input.IsMouseButtonPressed(MouseButton.Middle))
            {
                _mouseMode = shift ? MouseMode.SpeedAdjust : MouseMode.Pan;
                _ignoreFirstMouseDelta = true;
                Input.LockMousePosition(forceCenter: true);
            }
            return;
        }

        bool released =
            (_mouseMode == MouseMode.Orbit &&
             (!Input.IsMouseButtonDown(MouseButton.Right) || !shift)) ||
            ((_mouseMode == MouseMode.Pan || _mouseMode == MouseMode.SpeedAdjust) &&
             Input.IsMouseButtonReleased(MouseButton.Middle));

        if (released)
            ReleaseMouse();
    }

    private void UpdateMouseInput()
    {
        if (_mouseMode == MouseMode.None)
            return;

        Vector2 delta = Input.AbsoluteMouseDelta;
        if (_ignoreFirstMouseDelta)
        {
            _ignoreFirstMouseDelta = false;
            return;
        }

        if (_mouseMode == MouseMode.SpeedAdjust)
        {
            _interactiveSpeedMultiplier = Math.Clamp(
                _interactiveSpeedMultiplier * MathF.Exp(-delta.Y * 0.006f),
                0.1f, 10f);
            return;
        }

        if (_mouseMode == MouseMode.Orbit)
        {
            _fitViewActive = false;
            _desiredYaw += delta.X * BaseRotationSensitivity * Settings.CameraRotationSpeed;
            _desiredPitch = Math.Clamp(
                _desiredPitch - delta.Y * BaseRotationSensitivity * Settings.CameraRotationSpeed,
                _mode == StrideCameraMode.Rts ? RtsMinimumPitch : MinimumPitch,
                _mode == StrideCameraMode.Rts ? RtsMaximumPitch : TopDownPitch);
            NormalizeYawRange();
            return;
        }

        if (_mouseMode == MouseMode.Pan)
            PanByMouseDelta(delta);
    }

    private void PanByMouseDelta(Vector2 delta)
    {
        delta *= Settings.CameraPanSpeed * _interactiveSpeedMultiplier;
        Vector2 center = new(_viewportWidth * 0.5f, _viewportHeight * 0.5f);
        if (!TryGetTargetPlanePoint(center - delta, _desiredTarget, _desiredYaw,
                _desiredPitch, _desiredDistance, out Vector3 before) ||
            !TryGetTargetPlanePoint(center, _desiredTarget, _desiredYaw,
                _desiredPitch, _desiredDistance, out Vector3 after))
            return;

        _fitViewActive = false;
        _desiredTarget.X += before.X - after.X;
        _desiredTarget.Z += before.Z - after.Z;
    }

    private void UpdateZoomInput(float wheel)
    {
        if (MathF.Abs(wheel) < 0.001f)
            return;

        _fitViewActive = false;
        _desiredDistance *= MathF.Pow(0.92f, wheel * Settings.CameraZoomSpeed);
        _desiredDistance = Math.Clamp(_desiredDistance, _minimumDistance, _maximumDistance);
    }

    private bool TryGetTargetPlanePoint(
        Vector2 screen, Vector3 target, float yaw, float pitch, float distance,
        out Vector3 point)
    {
        point = default;
        Vector3 cameraPosition = target + CalculateCameraOffset(yaw, pitch, distance);
        Vector3 forward = Vector3.Normalize(target - cameraPosition);
        Vector3 right = new(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));
        Vector3 up = CalculateCameraUp(yaw, pitch);

        float aspect = _viewportWidth / (float)_viewportHeight;
        float halfFovTangent = MathF.Tan(FovDegrees * MathF.PI / 360f);
        float nx = (screen.X / _viewportWidth * 2f - 1f) * aspect * halfFovTangent;
        float ny = (1f - screen.Y / _viewportHeight * 2f) * halfFovTangent;
        Vector3 ray = Vector3.Normalize(forward + right * nx + up * ny);

        if (MathF.Abs(ray.Y) < 0.0001f)
            return false;

        float t = (target.Y - cameraPosition.Y) / ray.Y;
        if (t <= 0f || t > distance * 8f)
            return false;

        point = cameraPosition + ray * t;
        return true;
    }

    private void UpdateKeyboardInput(float dt)
    {
        if (Input.IsKeyPressed(Keys.T))
            ResetTopDownView();

        float x = 0f;
        float z = 0f;
        if (Input.IsKeyDown(Keys.D)) x += 1f;
        if (Input.IsKeyDown(Keys.A)) x -= 1f;
        if (Input.IsKeyDown(Keys.W)) z += 1f;
        if (Input.IsKeyDown(Keys.S)) z -= 1f;
        if (x == 0f && z == 0f)
            return;

        _fitViewActive = false;
        Vector3 forward = new(-MathF.Sin(_desiredYaw), 0f, -MathF.Cos(_desiredYaw));
        Vector3 right = new(MathF.Cos(_desiredYaw), 0f, -MathF.Sin(_desiredYaw));
        Vector3 direction = forward * z + right * x;
        if (direction.LengthSquared() > 1f)
            direction = Vector3.Normalize(direction);

        float speed = CurrentMovementSpeedMetersPerSecond;
        if (IsShiftDown())
            speed *= 2.2f;
        _desiredTarget += direction * speed * dt;
    }

    public void ResetTopDownView()
    {
        _fitViewActive = true;
        _target = _desiredTarget = _topDownTarget;
        _yaw = _desiredYaw = 0f;
        _pitch = _desiredPitch = TopDownPitch;
        float span = SparseVoxelFieldFactory.PageSpanSamples *
            SparseVoxelField.VoxelSizeMeters * 13f;
        _distance = _desiredDistance = CalculateFitDistance(
            span, span, _viewportWidth, _viewportHeight);
        ResetSmoothing();
        ApplyCamera();
    }

    public void FocusLowerTunnel()
    {
        Vector3 target = new(
            Field.Width * SparseVoxelField.VoxelSizeMeters * 0.5f,
            17f,
            Field.Depth * SparseVoxelField.VoxelSizeMeters * 0.5f);
        FocusOn(target, 108f, 0.82f);
    }

    public void FocusUpperPassage()
    {
        Vector3 target = new(
            Field.Width * SparseVoxelField.VoxelSizeMeters * 0.5f,
            28f,
            Field.Depth * SparseVoxelField.VoxelSizeMeters * 0.5f);
        FocusOn(target, 34f, 0.82f);
    }

    public void FocusOn(Vector3 target, float distance, float pitch)
    {
        _fitViewActive = false;
        _target = _desiredTarget = target;
        _yaw = _desiredYaw = 0f;
        float minimumPitch = _mode == StrideCameraMode.Rts ? RtsMinimumPitch : MinimumPitch;
        float maximumPitch = _mode == StrideCameraMode.Rts ? RtsMaximumPitch : TopDownPitch;
        _pitch = _desiredPitch = Math.Clamp(pitch, minimumPitch, maximumPitch);
        _distance = _desiredDistance = Math.Clamp(distance, _minimumDistance, _maximumDistance);
        ResetSmoothing();
        ApplyCamera();
    }

    private void SetMode(StrideCameraMode mode)
    {
        _mode = mode;
        Settings.CameraMode = mode;
        if (mode == StrideCameraMode.TopDown)
        {
            _fitViewActive = true;
            _yaw = _desiredYaw = 0f;
            _pitch = _desiredPitch = TopDownPitch;
            float span = SparseVoxelFieldFactory.PageSpanSamples *
                SparseVoxelField.VoxelSizeMeters * 13f;
            _distance = _desiredDistance =
                CalculateFitDistance(span, span, _viewportWidth, _viewportHeight);
        }
        else
        {
            _fitViewActive = false;
            float min = mode == StrideCameraMode.Rts ? RtsMinimumPitch : MinimumPitch;
            float max = mode == StrideCameraMode.Rts ? RtsMaximumPitch : TopDownPitch;
            _pitch = _desiredPitch = Math.Clamp(_desiredPitch, min, max);
        }
        ResetSmoothing();
    }

    private float CalculateFitDistance(float worldWidth, float worldDepth, int width, int height)
    {
        float aspect = Math.Max(1, width) / (float)Math.Max(1, height);
        float verticalSpan = MathF.Max(worldDepth, worldWidth / aspect);
        float halfFovTangent = MathF.Tan(FovDegrees * MathF.PI / 360f);
        return Math.Clamp(verticalSpan * 0.5f / halfFovTangent * 1.08f,
            _minimumDistance, _maximumDistance);
    }

    private void ApplyCamera()
    {
        Vector3 position = _target + CalculateCameraOffset(_yaw, _pitch, _distance);
        Vector3 up = CalculateCameraUp(_yaw, _pitch);
        _camera.ViewMatrix = Matrix.LookAtRH(position, _target, up);
    }

    private static float FindSurfaceHeight(SparseVoxelField field, int x, int z)
    {
        for (int y = field.Height; y >= 0; y--)
        {
            if (field.GetDensity(x, y, z) > 0f)
                return (y + 1) * SparseVoxelField.VoxelSizeMeters;
        }

        return field.Height * SparseVoxelField.VoxelSizeMeters * 0.5f;
    }

    private static Vector3 CalculateCameraOffset(float yaw, float pitch, float distance)
    {
        float horizontal = distance * MathF.Cos(pitch);
        return new Vector3(
            MathF.Sin(yaw) * horizontal,
            MathF.Sin(pitch) * distance,
            MathF.Cos(yaw) * horizontal);
    }

    private static Vector3 CalculateCameraUp(float yaw, float pitch) =>
        Vector3.Normalize(new Vector3(
            -MathF.Sin(yaw) * MathF.Sin(pitch),
            MathF.Cos(pitch),
            -MathF.Cos(yaw) * MathF.Sin(pitch)));

    private bool IsShiftDown() =>
        Input.IsKeyDown(Keys.LeftShift) || Input.IsKeyDown(Keys.RightShift);

    private void NormalizeYawRange()
    {
        const float fullTurn = MathF.Tau;
        if (MathF.Abs(_desiredYaw) < fullTurn * 8f)
            return;
        float offset = MathF.Round(_desiredYaw / fullTurn) * fullTurn;
        _desiredYaw -= offset;
        _yaw -= offset;
    }

    private void ResetSmoothing()
    {
        _targetVelocity = Vector3.Zero;
        _yawVelocity = 0f;
        _pitchVelocity = 0f;
        _distanceVelocity = 0f;
    }

    private static Vector3 SmoothDamp(
        Vector3 current, Vector3 target, ref Vector3 velocity, float smoothTime, float dt)
    {
        float omega = 2f / MathF.Max(0.0001f, smoothTime);
        float x = omega * dt;
        float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        Vector3 change = current - target;
        Vector3 temp = (velocity + omega * change) * dt;
        velocity = (velocity - omega * temp) * exp;
        return target + (change + temp) * exp;
    }

    private static float SmoothDamp(
        float current, float target, ref float velocity, float smoothTime, float dt)
    {
        float omega = 2f / MathF.Max(0.0001f, smoothTime);
        float x = omega * dt;
        float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        float change = current - target;
        float temp = (velocity + omega * change) * dt;
        velocity = (velocity - omega * temp) * exp;
        return target + (change + temp) * exp;
    }

    public void ReleaseMouse()
    {
        if (_mouseMode == MouseMode.None)
            return;
        _mouseMode = MouseMode.None;
        Input.UnlockMousePosition();
    }
}
