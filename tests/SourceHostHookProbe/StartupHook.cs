using Terraria;
using Terraria.Net;
using Terraria.Net.Sockets;
using TerrariaRuntime;

// A local test-only startup hook. This exercises the native source call sites
// in a real dedicated-server process, rather than calling helpers in isolation.
public static class StartupHook
{
    private static int packetPass, receive, budget, tileWriter, packetWriter, sendReadOnly, borrowed;

    public static void Initialize()
    {
        Hooks.Netplay.ServerTcpListenerFactory = () =>
        {
            Trace("listener");
            return new ProbeSocket(new TcpSocket());
        };
        Hooks.Netplay.ServerPendingConnectionLimit = 8;
        Hooks.Netplay.ServerConnectionAdmission = _ =>
        {
            Trace("admission");
            return true;
        };
        Hooks.Netplay.ServerPacketPass = () =>
        {
            Once(ref packetPass, "packet-pass");
            for (int i = 0; i < Netplay.Clients.Length; i++)
                NetMessage.CheckBytes(i);
        };
        Hooks.Netplay.ServerConnectionActivated += (slot, socket) =>
        {
            var client = Netplay.Clients[slot];
            if (client.Socket == socket && client.Data.Count == 0 && client.ClientUUID is null)
            {
                client.Data["probe"] = true;
                Trace("activated", slot);
            }
        };
        Hooks.MessageBuffer.GetData += (_, e) => Once(ref receive, "receive");
        Hooks.MessageBuffer.ClientUUIDReceived += (_, e) =>
        {
            int slot = e.Instance.whoAmI;
            if (e.Event == HookEvent.Before)
                Trace("uuid-before", slot);
            else if (!string.IsNullOrEmpty(e.ClientUUID) && Netplay.Clients[slot].ClientUUID == e.ClientUUID)
                Trace("uuid-after", slot);
        };
        Hooks.Netplay.ServerPlayerBeforeWorldData += (slot, _) =>
        {
            if (Netplay.Clients[slot].State == 2)
                Trace("world-data", slot);
        };
        Hooks.Netplay.ServerPlayerEnteringWorld += (slot, _) =>
        {
            if (Netplay.Clients[slot].State == 10)
                Trace("world-entry", slot);
        };
        Hooks.Netplay.ServerConnectionClosing += (slot, socket) =>
        {
            var client = Netplay.Clients[slot];
            if (client.Socket == socket && client.Data.ContainsKey("probe") &&
                !string.IsNullOrEmpty(client.ClientUUID))
                Trace("closing", slot);
        };
        Hooks.Netplay.ServerConnectionClosed += (slot, _) =>
        {
            var client = Netplay.Clients[slot];
            if (client.Socket is null && client.Data.Count == 0 && client.ClientUUID is null)
                Trace("closed", slot);
        };
        Hooks.NetMessage.ServerFrameBudget = _ =>
        {
            Once(ref budget, "frame-budget");
            return 8;
        };
        Hooks.NetMessage.WriteServerTileBlock = (_, _, _, _, _) =>
        {
            Once(ref tileWriter, "tile-writer");
            return false; // Deliberately retain vanilla serialization.
        };
        Hooks.NetMessage.CreatePacketWriter += (_, _) => Once(ref packetWriter, "packet-writer");
        Hooks.NetMessage.SendData += (_, e) =>
        {
            if (e.MsgType == 3 && e.RemoteClient >= 0)
                Trace(e.Event == HookEvent.Before ? "send-before" : "send-after", e.RemoteClient);
        };
        global::HookEvents.Terraria.NetMessage.SendData += (_, e) =>
        {
            if (e.msgType == 3 && e.remoteClient >= 0)
                Trace("generated-send", e.remoteClient);
        };
        // Observe exactly one send through the mutable hook and then leave
        // subsequent packets on the synchronous borrowed transport path.
        global::HookEvents.Terraria.NetMessage.SendPacket += ObserveOwnedPacket;
        Hooks.NetMessage.SendBytesReadOnly += (ref Hooks.NetMessage.ReadOnlySendBytesContext e) =>
        {
            if (e.Data.Length >= 3 && (e.Data[0] | e.Data[1] << 8) == e.Data.Length)
                Once(ref sendReadOnly, "send-readonly");
        };
        Hooks.NetMessage.PlayerAnnounce += (_, e) => Trace("announce", e.Plr);
        Hooks.Main.DedicatedWorldSaveCompleted += (success, _) =>
        {
            if (success)
                Trace("save-completed");
        };
        Hooks.Main.CommandProcess += (_, e) =>
        {
            if (e.Command != "source-host-probe")
                return;
            e.Result = HookResult.Cancel;
            Trace("console-cancelled");
        };
    }

    private static void Once(ref int state, string name)
    {
        if (Interlocked.Exchange(ref state, 1) == 0)
            Trace(name);
    }

    private static void Trace(string name, int? slot = null) =>
        Console.WriteLine(slot is int id ? $"source-host:{name}:{id}" : $"source-host:{name}");

    private static void ObserveOwnedPacket(object? sender, global::HookEvents.Terraria.NetMessage.SendPacketEventArgs e)
    {
        if (e.data.Length >= 3 && (e.data[0] | e.data[1] << 8) == e.data.Length)
            Trace("generated-owned");
        global::HookEvents.Terraria.NetMessage.SendPacket -= ObserveOwnedPacket;
    }

    // This fixture explicitly satisfies the borrowed packet lifetime contract.
    // The real vanilla transport continues to own its asynchronous byte array.
    private sealed class ProbeSocket(ISocket inner) : ISocket, IBorrowedPacketSocket
    {
        public void Close() => inner.Close();
        public bool IsConnected() => inner.IsConnected();
        public void Connect(RemoteAddress address) => inner.Connect(address);
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object state = null!) =>
            inner.AsyncSend(data, offset, size, callback, state);
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object state = null!) =>
            inner.AsyncReceive(data, offset, size, callback, state);
        public bool IsDataAvailable() => inner.IsDataAvailable();
        public bool StartListening(SocketConnectionAccepted callback) => inner.StartListening(socket => callback(new ProbeSocket(socket)));
        public void StopListening() => inner.StopListening();
        public RemoteAddress GetRemoteAddress() => inner.GetRemoteAddress();
        public void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object state)
        {
            Once(ref borrowed, "send-borrowed");
            byte[] owned = packet.ToArray();
            inner.AsyncSend(owned, 0, owned.Length, callback, state);
        }
    }
}
