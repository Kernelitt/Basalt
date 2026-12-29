// sandbox/Basalt.Sandbox/NetworkLayer.cs
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Basalt.Net;
using Basalt.Physics;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.RakNetApi;

internal sealed class NetworkLayer : Layer
{
    private const ushort GroundBody = ushort.MaxValue;
    private static readonly byte MsgReset = (byte)DefaultMessageIDTypes.UserPacketEnum;
    private static readonly byte MsgSpawn = (byte)(DefaultMessageIDTypes.UserPacketEnum + 1);
    private static readonly byte MsgSnap = (byte)(DefaultMessageIDTypes.UserPacketEnum + 10);


    private const int SnapHeader = 8;
    private const int SnapBody = 20;
    private const int PerChunk = 56;          // 8 + 56*20 = 1128 < MTU
    private const float PhysStep = 1f / 60f;
    private const float SendRate = 0.05f;     // 20 Hz

    private VulkanRenderer _r = null!;
    private Forward3D _forward = null!;
    private Mesh3D _cube = null!, _ground = null!;
    private Material[] _mats = [];
    private Material _floorMat = null!;
    private NetPeer _net = null!;
    private JoltWorld? _world;

    private readonly List<float3> _half = []; 
    private readonly Dictionary<ushort, RemoteBody> _remote = [];
    private readonly List<DrawItem> _items = [];
    private readonly List<string> _log = [];
    private readonly CameraController _cam = new();
    private readonly Random _rng = new(1234);

    private uint _tick;
    private double _physAcc;
    private float _sendTimer, _interpDelay = 0.1f, _loss;
    private int _port = 60000, _lag, _dropped, _spawnCount = 300;
    private bool _attached;
    private long _snapBytes;
    private float _snapRateTimer, _snapKbps;
    private int _snapBytesAccum;

    public unsafe override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _forward = new Forward3D(_r, 8192);
        _cube = Mesh3D.Cube(_r);
        _ground = Mesh3D.Plane(_r, 40f);
        _mats =
        [
            new Material { BaseColor = new float4(0.90f, 0.45f, 0.30f, 1), Metallic = 0.4f, Roughness = 0.7f },
            new Material { BaseColor = new float4(0.35f, 0.65f, 0.95f, 1), Metallic = 0.4f, Roughness = 0.7f },
            new Material { BaseColor = new float4(0.55f, 0.85f, 0.45f, 1), Metallic = 0.4f, Roughness = 0.7f },
        ];
        _floorMat = new Material { BaseColor = new float4(0.34f, 0.35f, 0.39f, 1), Metallic = 0.7f, Roughness = 0.6f };

        _net = new NetPeer();
        _net.Connected += OnConnected;
        _net.Disconnected += OnDisconnected;
        _net.Failed += e => Say($"ERROR: {e.Describe()}");
        _net.Router.On<WorldReset>((_, m) => { _remote.Clear(); _half.Clear(); Say($"world reset ({m.Count} bodies)"); });
        _net.Router.On<BodySpawn>((_, m) => AddRemote(m.Entity, m.Half));
        _net.Message += OnRaw;

        _cam.Camera.Position = new float3(0, 14, 34);
        _cam.Camera.Pitch = -0.35f;
        _attached = true;
        Say("Offline. Host — серверная физика; Join — интерполяция.");
    }

    private void Say(string s) { _log.Add(s); if (_log.Count > 12) _log.RemoveAt(0); }

    private void OnConnected(PeerId id)
    {
        if (_net.Role != NetRole.Server) { Say("connected to server"); return; }
        _net.Send(id, new WorldReset((ushort)_half.Count));
        for (int i = 0; i < _half.Count; i++)
            _net.Send(id, new BodySpawn((ushort)i, _half[i]));
        Say($"client {id} joined, sent {_half.Count} bodies");
    }

    private void OnDisconnected(PeerId id)
    {
        if (_net.Role == NetRole.Client) { _remote.Clear(); _half.Clear(); }
        Say($"disconnected {id}");
    }

    private void AddRemote(ushort id, float3 half)
    {
        while (_half.Count <= id) _half.Add(new float3(0.5f, 0.5f, 0.5f));
        _half[id] = half;
        _remote[id] = new RemoteBody(id);
    }

    private void Host()
    {
        var err = _net.Host((ushort)_port, 8);
        Say(err.Describe());
        if (err != NetError.None) return;
        _world = new JoltWorld(4096);
        _world.AddBox(new float3(40f, 0.5f, 40f), new float3(0, -0.5f, 0), floatQuat.Identity, isStatic: true);
        SpawnBatch(_spawnCount);
    }

    private void SpawnBatch(int n)
    {
        if (_world is null) return;
        for (int i = 0; i < n; i++)
        {
            float s = 0.35f + (float)_rng.NextDouble() * 0.45f;
            var half = new float3(s, s, s);
            var pos = new float3(
                (float)(_rng.NextDouble() * 24 - 12),
                6f + (float)(_rng.NextDouble() * 26),
                (float)(_rng.NextDouble() * 24 - 12));
            float ang = (float)(_rng.NextDouble() * MathF.Tau);
            float sh = MathF.Sin(ang * 0.5f);
            var rot = new floatQuat(sh * 0.577f, sh * 0.577f, sh * 0.577f, MathF.Cos(ang * 0.5f));

            int index = _world.AddBox(half, pos, rot) - 1;
            ushort id = (ushort)index;
            while (_half.Count <= id) _half.Add(half);
            _half[id] = half;
            _net.Broadcast(new BodySpawn(id, half));
        }
        Say($"spawned {n} bodies (total {_half.Count})");
    }

    private void ResetWorld()
    {
        if (_world is null) return;
        _world.Clear();
        _half.Clear();
        _world.AddBox(new float3(40f, 0.5f, 40f), new float3(0, -0.5f, 0), floatQuat.Identity, isStatic: true);
        _net.Broadcast(new WorldReset(0));
        _tick = 0;
        SpawnBatch(_spawnCount);
    }

    private void SendSnapshots()
    {
        if (_world is null || _half.Count == 0) return;
        for (int first = 0; first < _half.Count; first += PerChunk)
        {
            int count = Math.Min(PerChunk, _half.Count - first);
            var w = new PacketWriter(MsgSnap, SnapHeader + count * SnapBody);
            w.U32(_tick).U16((ushort)first).U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                int body = first + i + 1;
                var p = _world.Position(body);
                var q = _world.Rotation(body);
                w.F32(p.X).F32(p.Y).F32(p.Z);
                w.I16(Q(q.X)).I16(Q(q.Y)).I16(Q(q.Z)).I16(Q(q.W));
            }
            _snapBytesAccum += w.Length;
            _net.Broadcast(w, reliable: false);
        }
    }

    private static short Q(float v) => (short)(Math.Clamp(v, -1f, 1f) * 32767f);
    private static float D(short v) => v / 32767f;

    private unsafe void OnRaw(PeerId from, byte id, byte* payload, int len)
    {
        if (id != MsgSnap || _net.Role != NetRole.Client) return;
        if (len < SnapHeader) { _dropped++; return; }
        var r = new PacketReader(payload, len);
        uint tick = r.U32();
        ushort first = r.U16();
        ushort count = r.U16();
        if (len < SnapHeader + count * SnapBody) { _dropped++; return; }

        double now = Glfw.Time;
        for (int i = 0; i < count; i++)
        {
            var p = new float3(r.F32(), r.F32(), r.F32());
            var q = new floatQuat(D(r.I16()), D(r.I16()), D(r.I16()), D(r.I16()));
            ushort bid = (ushort)(first + i);
            if (_remote.TryGetValue(bid, out var rb)) rb.Push(now, p, q, tick);
        }
        _snapBytes += len;
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        _net.Update();
        _cam.Look(input);
    }

    public override void OnUpdate(double dt)
    {
        _cam.Move(dt, App.Input);

        if (_net.Role == NetRole.Server && _world is not null)
        {
            _physAcc += dt;
            int steps = 0;
            while (_physAcc >= PhysStep && steps < 4)
            {
                _world.Step(PhysStep);
                _physAcc -= PhysStep;
                _tick++;
                steps++;
            }
            _sendTimer += (float)dt;
            if (_sendTimer >= SendRate) { _sendTimer = 0; SendSnapshots(); }
        }

        _snapRateTimer += (float)dt;
        if (_snapRateTimer >= 1f)
        {
            _snapKbps = _snapBytesAccum / 1024f / _snapRateTimer;
            _snapBytesAccum = 0;
            _snapRateTimer = 0;
        }
    }

    public override void OnRender(in GameTime time)
    {
        double renderTime = time.TotalTime - _interpDelay;
        _items.Clear();
        _items.Add(new DrawItem(_ground, _floorMat, float4x4.Identity));

        if (_net.Role == NetRole.Server && _world is not null)
        {
            for (int i = 0; i < _half.Count; i++)
            {
                int body = i + 1;
                var p = _world.Position(body);
                var q = _world.Rotation(body);
                _items.Add(new DrawItem(_cube, _mats[i % 3], Transform(_half[i], p, q)));
            }
        }
        else
        {
            foreach (var kv in _remote)
            {
                kv.Value.Sample(renderTime);
                int i = kv.Key;
                if (i >= _half.Count) continue;
                _items.Add(new DrawItem(_cube, _mats[i % 3], Transform(_half[i], kv.Value.Position, kv.Value.Rotation)));
            }
        }

        float aspect = (float)_r.Extent.Width / Math.Max(1, _r.Extent.Height);
        _forward.Render(_items, _cam.Camera, aspect, new float3(0.5f, -1.4f, 0.35f));
    }

    private static float4x4 Transform(float3 half, float3 pos, floatQuat rot) =>
        float4x4.CreateScale(half * 2f) * float4x4.CreateFromQuaternion(rot) * float4x4.CreateTranslation(pos);

    public override void OnImGui()
    {
        if (!_attached) return;
        ImGui.Begin("Physics Net"u8);
        ImGui.Text($"role: {_net.Role}  peers: {_net.ConnectionCount}");
        ImGui.Text($"bodies: {_half.Count}  tick: {_tick}");
        ImGui.Text($"snap out: {_snapKbps:F0} KB/s   in: {_snapBytes / 1024.0:F0} KB   dropped: {_dropped}");
        ImGui.SliderFloat("Interp delay"u8, ref _interpDelay, 0f, 0.3f);
        ImGui.SliderInt("Port"u8, ref _port, 1024, 65535);

        if (!_net.IsOnline)
        {
            ImGui.SliderInt("Bodies"u8, ref _spawnCount, 50, 1500);
            if (ImGui.Button("Host"u8)) Host();
            ImGui.SameLine();
            if (ImGui.Button("Join localhost"u8)) Say(_net.Join("127.0.0.1", (ushort)_port).Describe());
        }
        else
        {
            if (_net.Role == NetRole.Server)
            {
                if (ImGui.Button("Spawn +100"u8)) SpawnBatch(100);
                ImGui.SameLine();
                if (ImGui.Button("Reset"u8)) ResetWorld();
            }
            if (ImGui.Button("Disconnect"u8))
            {
                _net.Stop(); _world?.Dispose(); _world = null;
                _remote.Clear(); _half.Clear(); Say("stopped");
            }
            ImGui.Separator();
            foreach (var pid in _net.PeerIds)
                ImGui.Text($"peer #{pid}  ping {_net.Ping(new PeerId(pid))} ms");
            ImGui.SliderFloat("Packet loss"u8, ref _loss, 0f, 0.5f);
            ImGui.SliderInt("Extra ping ms"u8, ref _lag, 0, 300);
            if (ImGui.Button("Apply lag sim"u8)) _net.Simulate(_loss, (ushort)_lag, (ushort)(_lag / 4));
        }

        ImGui.Separator();
        foreach (var line in _log) ImGui.Text(line);
        ImGui.End();
    }

    public override void OnDetach()
    {
        if (!_attached) return;
        _attached = false;
        _net.Dispose();
        _world?.Dispose();
        _forward.Dispose();
        _cube.Dispose(); _ground.Dispose();
    }
}

internal readonly record struct WorldReset(ushort Count) : INetMessage<WorldReset>
{
    public static byte Id => (byte)DefaultMessageIDTypes.UserPacketEnum;
    public void Write(PacketWriter w) => w.U16(Count);
    public static WorldReset Read(ref PacketReader r) => new(r.U16());
}

internal readonly record struct BodySpawn(ushort Entity, float3 Half) : INetMessage<BodySpawn>
{
    public static byte Id => (byte)(DefaultMessageIDTypes.UserPacketEnum + 1);
    public void Write(PacketWriter w) { w.U16(Entity); w.F32(Half.X).F32(Half.Y).F32(Half.Z); }
    public static BodySpawn Read(ref PacketReader r) => new(r.U16(), new float3(r.F32(), r.F32(), r.F32()));
}