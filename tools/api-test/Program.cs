// The speaker API outside the game: api/SpeakerApi.cs against the mod's real code, with the game's ModAPI faked. It checks
// what is offered, sent, received and queued; how it sounds only the game can tell.
//
//   dotnet run --project tools/api-test        about 10 s; exits 1 if something fails
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using AudioSpeaker;
using AudioSpeakerApi;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace ApiTest
{
    internal static class Program
    {
        private static int Main()
        {
            string game = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "GameDir").Value;
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                string file = Path.Combine(game, name.Name + ".dll");
                return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
            };
            return Checks.Run();   // its own class: the game's types load only after the line above
        }
    }

    /// <summary>An interface of the game, answered by a function.</summary>
    public class Fake : DispatchProxy
    {
        private Func<string, object[], object> m_answer;

        protected override object Invoke(MethodInfo method, object[] args)
        {
            object result = m_answer(method.Name, args);
            Type type = method.ReturnType;
            return result ?? (type != typeof(void) && type.IsValueType ? Activator.CreateInstance(type) : null);
        }

        public static T Of<T>(Func<string, object[], object> answer) where T : class
        {
            T fake = Create<T, Fake>();
            ((Fake)(object)fake).m_answer = answer;
            return fake;
        }
    }

    internal static class Checks
    {
        private const BindingFlags All = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        private const int Rate = SpeakerApi.Rate, Frame = 1440, OfferId = 4721305, RequestId = 4721306;

        private sealed class Message { public ulong To; public byte[] Data; public double At; }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly List<Message> Sent = new List<Message>();
        private static readonly Queue<Action> Done = new Queue<Action>();   // background work, for the game's thread
        private static readonly IMyPlayer[] Players = { Player(11, 5), Player(22, 45), Player(33, 500) };
        private static bool s_dedicated, s_server;
        private static ulong s_me;
        private static int s_failed;

        public static int Run()
        {
            MyLog.Default = new MyLog(true);
            MyAPIGateway.Multiplayer = Fake.Of<IMyMultiplayer>((name, a) =>
            {
                if (name == "SendMessageTo") Sent.Add(new Message { To = (ulong)a[2], Data = (byte[])a[1], At = Now });
                return name == "get_IsServer" ? s_server : name == "get_MyId" ? s_me : (object)null;
            });
            MyAPIGateway.Players = Fake.Of<IMyPlayerCollection>((name, a) =>
            {
                if (name == "GetPlayers") ((List<IMyPlayer>)a[0]).AddRange(Players.Where((Func<IMyPlayer, bool>)a[1]));
                return null;
            });
            MyAPIGateway.Parallel = Fake.Of<IMyParallelTask>((name, a) =>
            {
                ThreadPool.QueueUserWorkItem(_ => { ((Action)a[0])(); lock (Done) Done.Enqueue((Action)a[1]); });
                return null;
            });
            MyAPIGateway.Entities = Fake.Of<IMyEntities>((name, a) => null);

            Worlds();
            OwnGame();
            byte[][] frames = Server();
            Client(frames);
            Host();
            Console.WriteLine(s_failed == 0 ? "all good" : s_failed + " FAILED");
            return s_failed == 0 ? 0 : 1;
        }

        /// <summary>A plugin's SpeakerApi over several worlds.</summary>
        private static void Worlds()
        {
            Console.WriteLine("\nfrom world to world");
            Game(server: false, dedicated: false);
            MyAPIGateway.Utilities = null;
            var api = new SpeakerApi();
            Is(!api.Ready && api.Open() == null, "in the menu: not ready");
            MyAPIGateway.Utilities = Utilities();
            api.Update();
            Is(!api.Ready, "a world without the mod: not ready");
            MusicClient mod = Mod();
            Is(api.Ready, "the mod loads after it: ready");
            SpeakerApi.Speaker old = api.Open();
            MyAPIGateway.Utilities.SendModMessage(RequestId, null);
            Is(old.Alive, "somebody else asks for the offer: the speaker lives on");
            Call(mod, "UnregisterApi");
            Is(!api.Ready && !old.Alive && !old.Play(Tone(1)), "world closed: the speaker is dead");
            MyAPIGateway.Utilities = Utilities();
            mod = Mod();
            api.Update();
            SpeakerApi.Speaker next = api.Open();
            Is(next.Play(Tone(1)) && !old.Alive, "the next world, the mod there first: a new speaker plays");
            old.Stop();
            Is(next.SecondsLeft == 1, "the old one, with the same id, can't touch it");
            api.Unload();
            MyAPIGateway.Utilities.SendModMessage(RequestId, null);
            Is(!api.Ready, "unloaded: takes no more offers");
        }

        /// <summary>A joined player's own game: plain sound in, nothing over the network.</summary>
        private static void OwnGame()
        {
            Console.WriteLine("\non a player's own game");
            Game(server: false, dedicated: false);
            MusicClient mod = Mod();
            var api = new SpeakerApi();
            Is(api.OpenForAll() == null, "for all: not where the world doesn't run");
            SpeakerApi.Speaker s = api.Open();
            byte[] tone = Tone(5);
            Is(s.PlaceAt(new Vector3D(1, 2, 3)) && s.Play(tone) && s.Play(tone) && s.SecondsLeft == 10, "two sounds of 5 s, one after the other");
            Is(Heard(mod, 1).SequenceEqual(Samples(tone).Concat(Samples(tone))), "every sample as it was handed over");
            Is(!s.PlaceOn(5) && !s.Play(new byte[1]) && !s.Play(null) && !s.Play(Tone(111)), "no such entity, no sound, over two minutes: refused");
            s.Stop();
            Is(s.SecondsLeft == 0 && s.Play(Tone(1)), "stopped, and plays again");
            int more = 0;
            for (int i = 0; i < 31; i++) if (api.Open().Play(Tone(1))) more++;
            Is(more == 31 && !api.Open().Play(Tone(1)), "32 at once, one more: refused");   // that a silent one makes room needs the game's voices
            Is(Sent.Count == 0, "nothing was sent");
        }

        /// <summary>A dedicated server, players at 5, 45 and 500 m. Returns what the first got of one sound.</summary>
        private static byte[][] Server()
        {
            Console.WriteLine("\non a dedicated server");
            Game(server: true, dedicated: true);
            MusicClient mod = Mod();
            var api = new SpeakerApi();
            Is(api.Ready && api.Open() == null, "ready, but nobody listens here");
            SpeakerApi.Speaker s = api.OpenForAll();
            Is(s.PlaceAt(Vector3D.Zero) && !s.PlaceOn(5), "at a point; not on an entity that isn't there");
            s.SetLevel(0.5f, 40);
            double start = Now;
            int early = 0;
            Is(s.Play(Tone(2.01)) && Math.Abs(s.SecondsLeft - 2.01) < 0.02, "plays 2.01 s");
            Tick(mod, 2.4, () => { if (Now - start < 0.3) early = To(11).Length; });
            Message[] got = To(11);
            Is(got.Length == 34 && To(22).Length == 34 && To(33).Length == 0, "34 frames to each in range (the second by the margin), none to the third");
            double ahead = got.Select((m, i) => i * Frame / (double)Rate - (m.At - start)).Skip(8).Min();
            Is(early < 15 && ahead > 0.2, $"{early} frames in the first 0.3 s, then each {ahead:0.00} s before it plays or earlier");
            Is(got.Max(m => m.Data.Length) <= 1000, "messages of at most 1000 bytes");
            byte[][] frames = got.Select(m => m.Data).ToArray();

            Sent.Clear();
            s.Play(Tone(5));
            Tick(mod, 0.5);
            int before = To(11).Length;
            s.Stop();
            Tick(mod, 0.5);
            Is(before > 5 && To(11).Length == before + 1 && Sent.Last().Data[1] == 2 && s.SecondsLeft == 0, "stop: one message about it, no sound after it");

            Sent.Clear();
            s.PlaceInHead();
            s.SetListeners(id => id == 33);
            s.Play(Tone(0.5));
            Tick(mod, 0.8);
            Is(Sent.Count == 9 && To(33).Length == 9, "a radio: only to its owner, however far");

            Sent.Clear();
            s.SetListeners(null);
            s.Play(Tone(0.2));
            double next = Now;
            int pieces = 0;
            Tick(mod, 2.2, () => { for (; pieces < 30 && Now > next; pieces++, next += 0.05) s.Play(Tone(0.05)); });
            Is(To(11).Length == 29, "live, in pieces of 50 ms: 1.7 s in 29 frames, filled up only at the end");

            Sent.Clear();
            s.SetListeners(id => { throw new InvalidOperationException("theirs"); });
            s.Play(Tone(0.3));
            Tick(mod, 0.5);
            Is(Sent.Count == 0 && s.Alive, "an error in their choice of listeners: silence, nothing worse");

            s.SetListeners(null);
            s.Play(Tone(1));
            s.Close();
            Tick(mod, 1.3);
            Is(To(11).Length == 17 && ((IDictionary)Get(mod, "m_shared")).Count == 0, "closed: played to its end, then forgotten");
            return frames;
        }

        /// <summary>A player's game, given what the server sent.</summary>
        private static void Client(byte[][] frames)
        {
            Console.WriteLine("\nwhat the server sends, on a player's game");
            Game(server: false, dedicated: false);
            MusicClient mod = Mod();
            long id = BitConverter.ToInt64(frames[0], 2);
            foreach (byte[] f in frames.Take(20)) Hear(mod, f, true);
            short[] sound = Samples(Tone(2.01)), heard = Heard(mod, id);
            Is(heard.Length == 20 * Frame && heard.Select((v, i) => Math.Abs(v - sound[i])).Max() <= 40, "1.2 s in order, as it was but for the codec");
            object source = Get(Stream(mod, id), "Api");
            Is(Math.Abs((float)Get(source, "Volume") - 0.5f) < 0.01f && (float)Get(source, "Range") == 40 && (int)Get(source, "Place") == 1, "with its volume, range and place");
            Hear(mod, frames[0], false);
            Hear(mod, frames[0].Take(300).ToArray(), true);
            Hear(mod, new byte[] { 9 }.Concat(frames[0].Skip(1)).ToArray(), true);
            Is(Heard(mod, id).Length == 20 * Frame, "not from the server, cut short, another version: ignored");
            foreach (byte[] f in frames.Concat(frames)) Hear(mod, f, true);
            Is(Heard(mod, id).Length <= 2 * Rate, "far behind: no more than 2 s waiting");
        }

        private static void Host()
        {
            Console.WriteLine("\non a host");
            Game(server: true, dedicated: false);
            s_me = 11;
            MusicClient mod = Mod();
            var api = new SpeakerApi();
            SpeakerApi.Speaker s = api.OpenForAll();
            byte[] tone = Tone(1);
            s.Play(tone);
            Tick(mod, 0.2);
            short[] heard = Heard(mod, -1);
            Is(heard.Length > 0 && heard.SequenceEqual(Samples(tone).Take(heard.Length)), "the host hears it as it was handed over");
            Is(To(11).Length == 0 && To(22).Length > 0 && To(33).Length > 0, "the others over the network");
        }

        private static void Is(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) s_failed++;
        }

        private static double Now => Clock.Elapsed.TotalSeconds;
        private static Message[] To(ulong player) => Sent.Where(m => m.To == player).ToArray();

        private static void Game(bool server, bool dedicated)
        {
            s_server = server;
            s_dedicated = dedicated;
            s_me = 0;
            Sent.Clear();
            MyAPIGateway.Utilities = Utilities();
        }

        private static IMyUtilities Utilities()
        {
            var handlers = new Dictionary<long, Action<object>>();
            return Fake.Of<IMyUtilities>((name, a) =>
            {
                if (name == "get_IsDedicated") return s_dedicated;
                Action<object> known;
                handlers.TryGetValue((long)a[0], out known);
                if (name == "RegisterMessageHandler") handlers[(long)a[0]] = known + (Action<object>)a[1];
                else if (name == "UnregisterMessageHandler") handlers[(long)a[0]] = known - (Action<object>)a[1];
                else if (name == "SendModMessage") known?.Invoke(a[1]);
                return null;
            });
        }

        private static IMyPlayer Player(ulong id, double x)
        {
            var character = Fake.Of<IMyCharacter>((name, a) => name == "GetPosition" ? new Vector3D(x, 0, 0) : (object)null);
            return Fake.Of<IMyPlayer>((name, a) => name == "get_SteamUserId" ? id : name == "get_Character" ? character : (object)null);
        }

        private static MusicClient Mod()
        {
            var mod = new MusicClient();
            Call(mod, "RegisterApi");
            return mod;
        }

        /// <summary>The game's ticks for that long.</summary>
        private static void Tick(MusicClient mod, double seconds, Action each = null)
        {
            for (double end = Now + seconds; Now < end; Thread.Sleep(16))
            {
                Call(mod, "UpdateShared");
                lock (Done)
                    while (Done.Count > 0) Done.Dequeue()();
                each?.Invoke();
            }
        }

        private static void Hear(MusicClient mod, byte[] message, bool fromServer) => Call(mod, "OnShared", (ushort)47214, message, 0ul, fromServer);
        private static object Call(object o, string method, params object[] a) => o.GetType().GetMethod(method, All).Invoke(o, a);
        private static object Get(object o, string field) => o.GetType().GetField(field, All).GetValue(o);
        private static object Stream(MusicClient mod, long id) => ((IDictionary)((Array)Get(mod, "m_streams")).GetValue(6))[id];
        private static short[] Heard(MusicClient mod, long id) => ((Queue<short[]>)Get(Stream(mod, id), "Pending")).SelectMany(p => p).ToArray();

        private static byte[] Tone(double seconds)
        {
            var pcm = new byte[(int)Math.Round(seconds * Rate) * 2];
            for (int i = 0; i < pcm.Length / 2; i++)
                BitConverter.GetBytes((short)(9000 * Math.Sin(2 * Math.PI * 440 * i / Rate))).CopyTo(pcm, 2 * i);
            return pcm;
        }

        private static short[] Samples(byte[] pcm) => Enumerable.Range(0, pcm.Length / 2).Select(i => BitConverter.ToInt16(pcm, 2 * i)).ToArray();
    }
}
