using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CouchLauncher;

/// <summary>
/// Talks to a Broadlink RM mini (3 or 4) on the Wi-Fi: finds it, learns a
/// button off the TV's own remote, and sends it back. Used for the TV power
/// button on the iPhone widget.
///
/// Straight to the device over the home network, no Broadlink cloud. The RM
/// has to be on the Wi-Fi already (set it up once in Broadlink's app) with
/// "Lock device" off in its settings there, or it ignores us.
///
/// The protocol follows python-broadlink (github.com/mjg59/python-broadlink).
/// </summary>
sealed class Broadlink
{
    const int Port = 80;

    // Which models put a length in front of each command. The rest of
    // Broadlink's range (plugs, bulbs) answers the same hello, so only these count.
    static readonly HashSet<int> Plain = new()
    {
        0x2737, 0x278F, 0x27B7, 0x27C2, 0x27C7, 0x27CC, 0x27CD, 0x27D0, 0x27D1, 0x27D3, 0x27DC, 0x27DE,
        0x2712, 0x272A, 0x273D, 0x277C, 0x2783, 0x2787, 0x278B, 0x2797, 0x279D, 0x27A1, 0x27A6, 0x27A9, 0x27C3,
    };
    static readonly HashSet<int> WithLength = new()
    {
        0x5F36, 0x6507, 0x6508,
        0x51DA, 0x5209, 0x520C, 0x520D, 0x5211, 0x5212, 0x5216, 0x521C, 0x6070, 0x610E, 0x610F, 0x62BC, 0x62BE,
        0x6364, 0x648D, 0x6539, 0x653A,
        0x520B, 0x5213, 0x5218, 0x6026, 0x6184, 0x61A2, 0x649B, 0x653C,
    };

    static readonly byte[] FirstKey = Convert.FromHexString("097628343fe99e23765c1513accf8b02");
    static readonly byte[] Iv = Convert.FromHexString("562e17996d093d28ddb3ba695a2e6f58");

    readonly IPEndPoint address;
    readonly byte[] mac;   // as it arrives in the hello, which is how packets want it back
    readonly int type;
    byte[] key = FirstKey;
    uint id;
    ushort count = (ushort)Random.Shared.Next(0x8000, 0x10000);

    Broadlink(IPEndPoint address, byte[] mac, int type)
    {
        this.address = address;
        this.mac = mac;
        this.type = type;
    }

    public override string ToString() => $"{address.Address} (type {type:X4})";

    /// <summary>The first RM that answers, signed in to and ready. Null if none does.</summary>
    public static async Task<Broadlink?> FindAsync(IEnumerable<IPAddress> from, IPEndPoint? target = null, CancellationToken token = default)
    {
        // Ask out of every real network adapter: a broadcast only leaves by one.
        var searches = from.Select(local => SearchAsync(local, target ?? new IPEndPoint(IPAddress.Broadcast, Port), token)).ToList();
        while (searches.Count > 0)
        {
            var done = await Task.WhenAny(searches);
            searches.Remove(done);
            if (await done is not { } found) continue;
            await found.SignInAsync(token);
            return found;
        }
        return null;
    }

    static async Task<Broadlink?> SearchAsync(IPAddress local, IPEndPoint target, CancellationToken token)
    {
        try
        {
            using var socket = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
            int port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            var hello = Hello(local, port);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                await socket.SendAsync(hello, target, token);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(1000);
                try
                {
                    while (true)
                    {
                        var reply = await socket.ReceiveAsync(wait.Token);
                        var data = reply.Buffer;
                        if (data.Length < 0x40) continue;
                        int type = data[0x34] | data[0x35] << 8;
                        if (Plain.Contains(type) || WithLength.Contains(type))
                            return new Broadlink(reply.RemoteEndPoint, data[0x3A..0x40], type);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Nothing this second; ask again.
                }
            }
        }
        catch (SocketException e)
        {
            Log.Write($"rm mini: can't search from {local}: {e.SocketErrorCode}");
        }
        return null;
    }

    static byte[] Hello(IPAddress local, int port)
    {
        var packet = new byte[0x30];
        var now = DateTimeOffset.Now;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0x08), (int)now.Offset.TotalHours);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x0C), (ushort)now.Year);
        packet[0x0E] = (byte)now.Minute;
        packet[0x0F] = (byte)now.Hour;
        packet[0x10] = (byte)(now.Year % 100);
        packet[0x11] = (byte)(now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek);
        packet[0x12] = (byte)now.Day;
        packet[0x13] = (byte)now.Month;
        var ip = local.GetAddressBytes();
        Array.Reverse(ip);
        ip.CopyTo(packet, 0x18);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x1C), (ushort)port);
        packet[0x26] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x20), Sum(packet));
        return packet;
    }

    /// <summary>Swaps the key every Broadlink device starts with for this session's own.</summary>
    async Task SignInAsync(CancellationToken token)
    {
        key = FirstKey;
        id = 0;
        var ask = new byte[0x50];
        ask.AsSpan(0x04, 16).Fill(0x31);
        ask[0x1E] = 1;
        ask[0x2D] = 1;
        "Test 1"u8.CopyTo(ask.AsSpan(0x30));
        var reply = await ExchangeAsync(0x65, ask, token);
        if (reply.Length < 0x14) throw new BroadlinkException(-1);
        id = BinaryPrimitives.ReadUInt32LittleEndian(reply);
        key = reply[0x04..0x14];
    }

    public Task SendAsync(byte[] code, CancellationToken token = default) => CommandAsync(0x02, code, token);

    /// <summary>
    /// Waits for a button on the TV's remote, pointed at the RM. Null if none
    /// came in time.
    /// </summary>
    public async Task<byte[]?> LearnAsync(TimeSpan patience, CancellationToken token = default)
    {
        await CommandAsync(0x03, Array.Empty<byte>(), token);
        var until = DateTime.UtcNow + patience;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(700, token);
            try
            {
                var heard = await CommandAsync(0x04, Array.Empty<byte>(), token);
                // 0x26 = infrared, then a repeat count, then how long the rest is.
                if (heard.Length < 8 || heard[0] != 0x26) continue;
                int length = 4 + (heard[2] | heard[3] << 8);
                return heard[..Math.Min(length, heard.Length)];
            }
            catch (BroadlinkException e) when (e.Code is -5 or -10)
            {
                // Nothing heard yet.
            }
        }
        return null;
    }

    async Task<byte[]> CommandAsync(uint command, byte[] data, CancellationToken token)
    {
        bool withLength = WithLength.Contains(type);
        int start = withLength ? 2 : 0;
        var payload = new byte[start + 4 + data.Length];
        if (withLength) BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)(data.Length + 4));
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(start), command);
        data.CopyTo(payload, start + 4);

        var reply = await ExchangeAsync(0x6A, payload, token);
        if (reply.Length < start + 4) return Array.Empty<byte>();
        int end = withLength ? Math.Min(reply.Length, BinaryPrimitives.ReadUInt16LittleEndian(reply) + 2) : reply.Length;
        return end > start + 4 ? reply[(start + 4)..end] : Array.Empty<byte>();
    }

    async Task<byte[]> ExchangeAsync(ushort kind, byte[] payload, CancellationToken token)
    {
        count = (ushort)((count + 1) | 0x8000);
        var body = Crypt(Pad(payload), encrypt: true);
        var packet = new byte[0x38 + body.Length];
        Convert.FromHexString("5aa5aa555aa5aa55").CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x24), (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x26), kind);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x28), count);
        mac.CopyTo(packet, 0x2A);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0x30), id);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x34), Sum(payload));
        body.CopyTo(packet, 0x38);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x20), Sum(packet));

        using var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Connect(address);
        // Wi-Fi drops the odd packet, so ask again if it goes quiet. Not for
        // sending: a repeat the RM did hear would switch the TV straight back off.
        bool sending = kind == 0x6A && payload.Length > 6;
        for (int attempt = 0; attempt < (sending ? 1 : 3); attempt++)
        {
            await socket.SendAsync(packet, token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(sending ? 3000 : 1500);
            try
            {
                while (true)
                {
                    var reply = (await socket.ReceiveAsync(wait.Token)).Buffer;
                    if (reply.Length < 0x38) continue;
                    int error = BinaryPrimitives.ReadInt16LittleEndian(reply.AsSpan(0x22));
                    if (error != 0) throw new BroadlinkException(error);
                    int length = (reply.Length - 0x38) / 16 * 16;
                    return length == 0 ? Array.Empty<byte>() : Crypt(reply[0x38..(0x38 + length)], encrypt: false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Quiet; try again.
            }
        }
        throw new BroadlinkException(BroadlinkException.NoAnswer);
    }

    static byte[] Pad(byte[] data)
    {
        Array.Resize(ref data, (data.Length + 15) / 16 * 16);
        return data;
    }

    byte[] Crypt(byte[] data, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return encrypt ? aes.EncryptCbc(data, Iv, PaddingMode.None) : aes.DecryptCbc(data, Iv, PaddingMode.None);
    }

    static ushort Sum(byte[] data)
    {
        int sum = 0xBEAF;
        foreach (byte b in data) sum += b;
        return (ushort)sum;
    }
}

sealed class BroadlinkException : Exception
{
    public const int NoAnswer = -4000;
    public int Code { get; }

    public BroadlinkException(int code) : base(code switch
    {
        NoAnswer => "no answer",
        -1 or -7 => $"refused ({code}): is Lock device on in the Broadlink app?",
        _ => $"error {code}",
    }) { Code = code; }
}
