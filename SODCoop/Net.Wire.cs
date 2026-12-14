using System;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SodCoop
{
    // The only place that decides how a message travels. Each lane is a stream of its own: a lost packet holds up its lane, not the others.
    internal static partial class Net
    {
        enum Lane : byte
        {
            State, // the shared world, who is who, what belongs to whom. Order matters between all of these. Anything not listed below.
            Event, // what a player or citizen does right now: shots, hits, chat
            Side,  // big or frequent things that must not hold up the rest: the save, player progress, a dragged body
            Loose, // sent again and again, so a lost one does not matter; may arrive late or twice (see Net.Motion.cs)
            Watch  // whole list each second, only the newest counts
        }
        const byte ChannelCount = 3; // State, Event, Side

        static Lane LaneOf(byte id)
        {
            switch (id)
            {
                case MsgAction: case MsgItem: case MsgHeld: case MsgNpcHit: case MsgPuppetHurt: case MsgNpcAct: case MsgSound: case MsgBodyFx:
                case MsgShot: case MsgWeapon: case MsgDown: case MsgRevive: case MsgKnock: case MsgIllegal: case MsgPermaDead: case MsgTalk:
                case MsgDebt: case MsgChat:
                    return Lane.Event;
                case MsgSaveReq: case MsgSaveMeta: case MsgSaveWant: case MsgSaveChunk: case MsgSaveDone: case MsgSaveFail: case MsgProfile: case MsgCorpse:
                    return Lane.Side;
                case MsgPos: case MsgObj: case MsgNpc: case MsgSnail: case MsgVoice:
                    return Lane.Loose;
                case MsgWatch:
                    return Lane.Watch;
                default:
                    return Lane.State;
            }
        }

        /// <summary>Host: to every player who is in the game (not to those still downloading the save). Client: to the host.</summary>
        static void SendMsg(NetDataWriter w)
        {
            if (!IsHost) { SendMsg(w, serverPeer); return; }
            for (int i = 0; i < players.Count; i++) SendMsg(w, players[i].peer);
        }

        static void SendMsg(NetDataWriter w, NetPeer to)
        {
            if (to == null) return;
            byte id = w.Data[0] == MsgRelay ? w.Data[2] : w.Data[0]; // a relayed message travels with the host's own ones of that kind
            var lane = LaneOf(id);
            try
            {
                if (lane == Lane.Loose) to.Send(w, 0, DeliveryMethod.Unreliable);
                else if (lane == Lane.Watch) to.Send(w, 0, DeliveryMethod.Sequenced);
                else to.Send(w, (byte)lane, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.L.LogWarning($"[NET] message {id} of {w.Length} bytes not sent: {e.Message}"); }
        }

        static void RelayFromPlayer(RP from, byte type, byte[] rest)
        {
            if (players.Count < 2) return;
            var w = new NetDataWriter();
            w.Put(MsgRelay); w.Put((byte)from.pid); w.Put(type); w.Put(rest, 0, rest.Length);
            foreach (var o in players) if (o != from) SendMsg(w, o.peer);
        }

        // ---------------------------------------------------------------- how the line is doing

        const float SilentAfter = 2f;
        static float heardAt; // when anything last came in

        static void TuneManager()
        {
            manager.ChannelsCount = ChannelCount;
            manager.DisconnectTimeout = 15000; // a short Wi-Fi or relay dropout must not cost a full rejoin
            manager.PingInterval = 400; // a lost ping counts as one that took this long: with the usual 1000 a line of 220 ms read as 500 and repeats came late. A ping above 400 reads as 400
        }

        static void TunePeer(NetPeer p)
        {
            p.ResendRttMultiplier = 1.5f; // repeat a lost packet sooner, at the price of a few needless repeats
            heardAt = UnityEngine.Time.realtimeSinceStartup;
        }

        static bool LineSilent { get { return serverPeer != null && UnityEngine.Time.realtimeSinceStartup - heardAt > SilentAfter; } }

        static string LineInfo(NetPeer p) { return p == null ? "no connection" : $"ping {p.RoundTripTime} ms"; }
    }
}
