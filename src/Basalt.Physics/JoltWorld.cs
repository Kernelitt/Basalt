// src/Basalt.Physics/JoltWorld.cs
using Brutal.JoltApi;
using Brutal.Numerics;

namespace Basalt.Physics;

public sealed class JoltWorld : IDisposable
{
    private const ushort StaticLayer = 0;
    private const ushort DynamicLayer = 1;

    private readonly TempAllocatorImpl _temp;
    private readonly JobSystemThreadPool _jobs;
    private readonly BroadPhaseLayerInterfaceTable _broad;
    private readonly ObjectLayerPairFilterTable _pairs;
    private readonly ObjectVsBroadPhaseLayerFilterTable _broadFilter;
    private readonly PhysicsSystem _system;
    private readonly BodyInterface _bodies;
    private readonly List<uint> _ids = [];

    public int Count => _ids.Count;

    public JoltWorld(uint maxBodies = 4096)
    {
        _temp = TempAllocatorImpl.Create(32 * 1024 * 1024);
        _jobs = JobSystemThreadPool.Create(8192, 8, -1);

        _broad = BroadPhaseLayerInterfaceTable.Create(2, 2);
        _broad.MapObjectToBroadPhaseLayer(StaticLayer, 0);
        _broad.MapObjectToBroadPhaseLayer(DynamicLayer, 1);

        _pairs = ObjectLayerPairFilterTable.Create(2);
        _pairs.EnableCollision(StaticLayer, DynamicLayer);
        _pairs.EnableCollision(DynamicLayer, DynamicLayer);

        _broadFilter = ObjectVsBroadPhaseLayerFilterTable.Create(_broad, 2, _pairs, 2);

        _system = PhysicsSystem.Create();
        _system.Init(maxBodies, 0, maxBodies, maxBodies, _broad, _broadFilter, _pairs);
        _bodies = _system.GetBodyInterface();
    }

    public static void Initialize()
    {
        Jolt.RegisterDefaultAllocator();
        Factory.Instance = Factory.Create();
        Jolt.RegisterTypes();
    }

    public static void Shutdown()
    {
        Jolt.UnregisterTypes();
        Factory.DestroyInstance();
    }

    public void Step(float dt) => _system.Update(dt, 1, _temp, _jobs);

    public int AddBox(float3 halfExtent, float3 pos, floatQuat rot, bool isStatic = false)
    {
        using var shape = BoxShapeSettings.Create(halfExtent, 0.05f, default);
        using var settings = BodyCreationSettings.Create(
            shape, pos, rot,
            isStatic ? MotionType.Static : MotionType.Dynamic,
            isStatic ? StaticLayer : DynamicLayer);
        var id = _bodies.CreateAndAddBody(settings, isStatic ? Activation.DontActivate : Activation.Activate);
        _ids.Add(id);
        return _ids.Count - 1;
    }

    public int AddSphere(float radius, float3 pos, bool isStatic = false)
    {
        using var shape = SphereShapeSettings.Create(radius, default);
        using var settings = BodyCreationSettings.Create(
            shape, pos, floatQuat.Identity,
            isStatic ? MotionType.Static : MotionType.Dynamic,
            isStatic ? StaticLayer : DynamicLayer);
        var id = _bodies.CreateAndAddBody(settings, isStatic ? Activation.DontActivate : Activation.Activate);
        _ids.Add(id);
        return _ids.Count - 1;
    }

    public float3 Position(int i) => _bodies.GetPosition(_ids[i]);
    public floatQuat Rotation(int i) => _bodies.GetRotation(_ids[i]);
    public bool IsActive(int i) => _bodies.IsActive(_ids[i]);
    public float3 LinearVelocity(int i) => _bodies.GetLinearVelocity(_ids[i]);
    public void SetLinearVelocity(int i, float3 v) => _bodies.SetLinearVelocity(_ids[i], v);
    public void AddImpulse(int i, float3 impulse) => _bodies.AddImpulse(_ids[i], impulse);
    public void SetGravity(float3 g) => _system.SetGravity(g);
    public void SetPosition(int i, float3 pos) => _bodies.SetPosition(_ids[i], pos, Activation.Activate);
    public void SetGravityFactor(int i, float factor) => _bodies.SetGravityFactor(_ids[i], factor);

    public void Clear()
    {
        foreach (var id in _ids)
        {
            _bodies.RemoveBody(id);
            _bodies.DestroyBody(id);
        }
        _ids.Clear();
    }

    public void Dispose()
    {
        Clear();
        _system.Dispose();
        _broadFilter.Dispose();
        _pairs.Dispose();
        _broad.Dispose();
        _jobs.Dispose();
        _temp.Dispose();
    }
}