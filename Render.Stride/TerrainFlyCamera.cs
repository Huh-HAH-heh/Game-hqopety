using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Input;

public sealed class TerrainFlyCamera : SyncScript
{
    public float MoveSpeed = 8f;
    public float FastMultiplier = 4f;
    public float MouseSensitivity = 2.2f;

    private float _yaw;
    private float _pitch = -0.12f;
    private bool _mouseLocked = true;

    public override void Start()
    {
        Input.LockMousePosition(forceCenter: true);
        _mouseLocked = true;
    }

    public override void Update()
    {
        if (Input.IsKeyPressed(Keys.Escape))
        {
            _mouseLocked = !_mouseLocked;
            if (_mouseLocked)
                Input.LockMousePosition(forceCenter: true);
            else
                Input.UnlockMousePosition();
        }

        if (_mouseLocked)
        {
            Vector2 delta = Input.MouseDelta;
            _yaw -= delta.X * MouseSensitivity;
            _pitch = MathUtil.Clamp(
                _pitch - delta.Y * MouseSensitivity,
                MathUtil.DegreesToRadians(-88f),
                MathUtil.DegreesToRadians(88f));
        }

        Quaternion rotation = Quaternion.RotationYawPitchRoll(_yaw, _pitch, 0f);
        Entity.Transform.Rotation = rotation;

        Vector3 movement = Vector3.Zero;
        if (Input.IsKeyDown(Keys.W)) movement.Z += 1f;
        if (Input.IsKeyDown(Keys.S)) movement.Z -= 1f;
        if (Input.IsKeyDown(Keys.D)) movement.X += 1f;
        if (Input.IsKeyDown(Keys.A)) movement.X -= 1f;
        if (Input.IsKeyDown(Keys.Space)) movement.Y += 1f;
        if (Input.IsKeyDown(Keys.LeftCtrl)) movement.Y -= 1f;

        if (movement.LengthSquared() > 1f)
            movement.Normalize();

        movement = Vector3.Transform(movement, rotation);
        float speed = MoveSpeed *
            (Input.IsKeyDown(Keys.LeftShift) ? FastMultiplier : 1f);
        float deltaSeconds = (float)Game.UpdateTime.Elapsed.TotalSeconds;

        Entity.Transform.Position += movement * (speed * deltaSeconds);
    }

    public override void Cancel()
    {
        if (_mouseLocked)
            Input.UnlockMousePosition();
        base.Cancel();
    }
}
