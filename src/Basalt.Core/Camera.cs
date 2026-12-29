// src/Basalt.Core/Camera.cs
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Basalt;

public static class Mat4
{
    public static float3 Norm(float3 v)
    {
        float l = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return l > 1e-8f ? new float3(v.X / l, v.Y / l, v.Z / l) : v;
    }
    public static float3 Cross(float3 a, float3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static float Dot(float3 a, float3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static float4x4 LookAt(float3 eye, float3 target, float3 up)
    {
        var z = Norm(new float3(target.X - eye.X, target.Y - eye.Y, target.Z - eye.Z));
        var x = Norm(Cross(up, z));
        var y = Cross(z, x);
        var m = float4x4.Identity;
        m.M11 = x.X; m.M12 = y.X; m.M13 = z.X; m.M14 = 0;
        m.M21 = x.Y; m.M22 = y.Y; m.M23 = z.Y; m.M24 = 0;
        m.M31 = x.Z; m.M32 = y.Z; m.M33 = z.Z; m.M34 = 0;
        m.M41 = -Dot(x, eye); m.M42 = -Dot(y, eye); m.M43 = -Dot(z, eye); m.M44 = 1;
        return m;
    }

    public static float4x4 Perspective(float fovY, float aspect, float near, float far)
    {
        float f = 1f / MathF.Tan(fovY * 0.5f);
        var m = default(float4x4);
        m.M11 = f / aspect;
        m.M22 = -f; 
        m.M33 = far / (far - near);
        m.M34 = 1;
        m.M43 = -near * far / (far - near);
        return m;
    }

    public static float4x4 Ortho(float l, float r, float b, float t, float n, float f)
    {
        var m = default(float4x4);
        m.M11 = 2 / (r - l); m.M22 = -2 / (t - b); m.M33 = 1 / (f - n); m.M44 = 1;
        m.M41 = (l + r) / (l - r); m.M42 = (t + b) / (t - b); m.M43 = -n / (f - n);
        return m;
    }

    public static float4x4 Translation(float x, float y, float z)
    { var m = float4x4.Identity; m.M41 = x; m.M42 = y; m.M43 = z; return m; }

    public static float4x4 RotationY(float a)
    {
        var m = float4x4.Identity;
        float c = MathF.Cos(a), s = MathF.Sin(a);
        m.M11 = c; m.M13 = -s; m.M31 = s; m.M33 = c;
        return m;
    }

    public static float4x4 Scale(float s)
    { var m = float4x4.Identity; m.M11 = m.M22 = m.M33 = s; return m; }
}

public sealed class Camera3D
{
    public float3 Position = new(0, 3, 7);
    public float Yaw = -MathF.PI / 2f;   
    public float Pitch = -0.3f;
    public float FovY = MathF.PI / 3f;
    public float Near = 0.1f, Far = 200f;

    public float3 Front => Mat4.Norm(new float3(
        MathF.Cos(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Sin(Yaw) * MathF.Cos(Pitch)));

    public float4x4 View => Mat4.LookAt(Position,
        new float3(Position.X + Front.X, Position.Y + Front.Y, Position.Z + Front.Z), new float3(0, 1, 0));

    public float4x4 Projection(float aspect) => Mat4.Perspective(FovY, aspect, Near, Far);
}

public sealed class CameraController
{
    public Camera3D Camera { get; } = new();
    public float MoveSpeed = 6f;
    public float LookSensitivity = 0.0025f;
    public void Look(InputState input)
    {
        if (!input.IsMouseDown((GlfwMouseButton)1)) return;
        Camera.Yaw -= (float)input.MouseDelta.X * LookSensitivity;
        Camera.Pitch = Math.Clamp(Camera.Pitch - (float)input.MouseDelta.Y * LookSensitivity, -1.5f, 1.5f);
    }
    public void Move(double dt, InputState input)
    {
        if (input.Scroll.Y != 0)
            MoveSpeed = Math.Clamp(MoveSpeed * (1f + (float)input.Scroll.Y * 0.15f), 0.5f, 100f);

        float d = MoveSpeed * (input.Shift ? 3f : 1f) * (float)dt;
        var f = Camera.Front;
        var flat = Mat4.Norm(new float3(f.X, 0, f.Z));
        var right = Mat4.Cross(new float3(0, 1, 0), flat);
        float3 p = Camera.Position;
        void Add(float3 v, float k) => p = new float3(p.X + v.X * k, p.Y + v.Y * k, p.Z + v.Z * k);

        if (input.IsKeyDown(GlfwKey.W)) Add(flat, d);
        if (input.IsKeyDown(GlfwKey.S)) Add(flat, -d);
        if (input.IsKeyDown(GlfwKey.D)) Add(right, d);
        if (input.IsKeyDown(GlfwKey.A)) Add(right, -d);
        if (input.IsKeyDown(GlfwKey.Space)) Add(new float3(0, 1, 0), d);
        if (input.IsKeyDown(GlfwKey.LeftControl)) Add(new float3(0, 1, 0), -d);
        Camera.Position = p;
    }
}