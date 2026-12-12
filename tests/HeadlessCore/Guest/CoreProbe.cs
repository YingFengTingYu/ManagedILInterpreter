using Flipside.Game;
using Flipside.Game.Racing;
using WindEngine;
using WindEngine.Resources;

public static class CoreProbe
{
    public static int OptionalRead(bool read) =>
        read ? File.ReadAllText("/package/disabled.txt").Length : 17;

    public static int Collections()
    {
        var empty = System.Collections.ObjectModel.ReadOnlyDictionary<int, int>.Empty;
        if (!ReferenceEquals(empty, System.Collections.ObjectModel.ReadOnlyDictionary<int, int>.Empty))
            throw new InvalidOperationException();
        var gate = new System.Threading.Lock();
        lock (gate)
        {
            if (!gate.IsHeldByCurrentThread) throw new InvalidOperationException();
        }
        if (gate.IsHeldByCurrentThread) throw new InvalidOperationException();
        var items = new (string Text, int N)[4];
        Array.Fill(items, ("value", 2), 1, 3);
        Array.Clear(items, 1, 1);
        var list = new List<(string Text, int N)>(items);
        list.RemoveRange(0, 1);
        list.CopyTo(items);
        var (q, r) = long.DivRem(-17, 3);
        return empty.Count + (int)(q + r) + items[1].Text.Length + items[2].N + (items[0].Text == null ? 10 : 0);
    }

    public static string Address(string value) => ResourceId.Parse(value).ToString();

    public static byte[] Binary(byte[] data)
    {
        using var payload = new ResourcePayload(data);
        return new BinaryResourceLoader().Load(default, payload).Bytes.ToArray();
    }

    public static long Vector(int x, int y)
    {
        var v = new b2Vec2(x, y);
        v.Normalize();
        v.MulM(new b2Mat22(FixMath.PI / 2));
        return (long)(v.x * 2 + v.y).Raw;
    }

    private static b2World world;
    private static b2Body ball;

    public static void Drop()
    {
        var bounds = new b2AABB { lowerBound = new b2Vec2(-50, -50), upperBound = new b2Vec2(50, 50) };
        world = new b2World(bounds, new b2Vec2(0, -10), false);
        var floor = world.CreateBody(new b2BodyDef { position = new b2Vec2(0, -0.5) });
        var box = new b2PolygonDef { friction = 0.3 };
        box.SetAsBox(15, 0.5);
        floor.CreateShape(box);
        ball = world.CreateBody(new b2BodyDef { position = new b2Vec2(0, 3) });
        ball.CreateShape(new b2CircleDef { radius = 0.5, density = 1, friction = 0.3 });
        ball.SetMassFromShapes();
        ball.SetLinearVelocity(new b2Vec2(2, 0));
    }

    public static byte[] Step()
    {
        world.Step(Fix.One / 60, 10);
        var p = ball.GetPosition();
        var v = ball.GetLinearVelocity();
        var state = new byte[65];
        Write(state, 0, p.x.Raw);
        Write(state, 16, p.y.Raw);
        Write(state, 32, v.x.Raw);
        Write(state, 48, v.y.Raw);
        state[64] = (byte)world.GetContactCount();
        return state;
    }

    private static void Write(byte[] bytes, int offset, Int128 value)
    {
        for (int i = 0; i < 16; i++)
        {
            bytes[offset + i] = (byte)value;
            value >>= 8;
        }
    }

    private static readonly byte[][] levels = new byte[16][];
    public static void Supply(int index, byte[] data) => levels[index] = data;

    private sealed class Tracks : IResourcePackage
    {
        public string Name => "flipside";
        public IReadOnlyList<ResourceDescriptor> Descriptors { get; }

        public Tracks()
        {
            var list = new ResourceDescriptor[levels.Length];
            for (int i = 0; i < list.Length; i++)
                list[i] = new ResourceDescriptor(new ResourceId(Name, "Level" + i.ToString("D2")),
                    "wind.binary", 1, "tracks", i.ToString());
            Descriptors = list;
        }

        public ResourcePayload Acquire(ResourceDescriptor descriptor) => new(levels[int.Parse(descriptor.Path)]);
        public void Dispose() { }
    }

    public static void LoadTracks()
    {
        using var resources = new ResourceManager(_ => throw new InvalidOperationException());
        resources.Register(new BinaryResourceLoader());
        resources.Mount(new Tracks());
        TrackContent.Load(resources);
    }

    private static RaceSession race;

    public static uint Start()
    {
        race = new RaceSession(1, true, 37);
        return race.Checksum();
    }

    public static uint Tick(byte first, byte second)
    {
        race.Tick(first, second);
        return race.Checksum();
    }

    public static void Finish() => race.Dispose();
}
