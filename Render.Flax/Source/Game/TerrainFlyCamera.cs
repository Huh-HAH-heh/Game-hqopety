using FlaxEngine;

/// <summary>
/// Runtime inspection camera for terrain surfaces and underground spaces.
/// WASD moves horizontally, Space/Ctrl moves vertically, Shift increases speed.
/// Mouse controls pitch and yaw.
/// </summary>
public sealed class TerrainFlyCamera : Script
{
    public float MoveSpeed = 12.0f;
    public float FastMultiplier = 4.0f;
    public float MouseSensitivity = 1.0f;

    private float _pitch;
    private float _yaw;

    public override void OnStart()
    {
        Float3 euler = Actor.Orientation.EulerAngles;
        _pitch = euler.X;
        _yaw = euler.Y;
    }

    public override void OnUpdate()
    {
        Screen.CursorVisible = false;
        Screen.CursorLock = CursorLockMode.Locked;

        Float2 mouseDelta = new(Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y"));
        mouseDelta *= MouseSensitivity;

        _pitch = Mathf.Clamp(_pitch + mouseDelta.Y, -88.0f, 88.0f);
        _yaw += mouseDelta.X;

        Transform transform = Actor.Transform;
        float rotationFactor = Mathf.Saturate(20.0f * Time.DeltaTime);
        transform.Orientation = Quaternion.Lerp(
            transform.Orientation,
            Quaternion.Euler(_pitch, _yaw, 0.0f),
            rotationFactor);

        float horizontal = Input.GetAxis("Horizontal");
        float forward = Input.GetAxis("Vertical");
        float vertical =
            (Input.GetKey(KeyboardKeys.Spacebar) ? 1.0f : 0.0f) -
            (Input.GetKey(KeyboardKeys.Control) ? 1.0f : 0.0f);

        Vector3 movement = new(horizontal, vertical, forward);
        if (movement.LengthSquared > 1.0f)
            movement.Normalize();

        movement = transform.TransformDirection(movement);
        float speed = MoveSpeed *
            (Input.GetKey(KeyboardKeys.Shift) ? FastMultiplier : 1.0f);

        transform.Translation += movement * speed * Time.DeltaTime;
        Actor.Transform = transform;
    }
}
