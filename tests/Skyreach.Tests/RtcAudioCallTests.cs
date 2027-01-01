using System.Net;
using Concentus;
using Concentus.Enums;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class RtcAudioCallTests
{
    [Fact]
    public void SrtpKeysMatchTheRfc3711Example()
    {
        var key = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
        var salt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");
        Assert.Equal("C61E7A93744F39EE10734AFE3FF7A087", Convert.ToHexString(Srtp.DeriveKey(key, salt, 0, 16)));
        Assert.Equal("CEBE321F6FF7716B6FD4AB49AF256A156D38BAA4", Convert.ToHexString(Srtp.DeriveKey(key, salt, 1, 20)));
        Assert.Equal("30CBBC08863D8C85D49DB34A9AE1", Convert.ToHexString(Srtp.DeriveKey(key, salt, 2, 14)));
    }

    // From libsrtp's srtp_driver test.
    [Fact]
    public void SrtpMatchesTheLibsrtpReferencePacket()
    {
        using var srtp = new Srtp(Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139"),
            Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6"));
        var packet = Convert.FromHexString("800F1234DECAFBADCAFEBABE" + string.Concat(Enumerable.Repeat("AB", 16)));
        Assert.Equal("800F1234DECAFBADCAFEBABE4E55DC4CE79978D88CA4D215949D2402B78D6ACC99EA179B8DBB",
            Convert.ToHexString(srtp.Protect(packet)));
    }

    [Fact]
    public void SrtpFollowsTheSequenceNumberAcrossItsWrapAndRejectsChangedPackets()
    {
        byte[] key = new byte[16], salt = new byte[14];
        using var send = new Srtp(key, salt);
        using var receive = new Srtp(key, salt);
        byte[] Packet(ushort sequence) => [0x80, 111, (byte)(sequence >> 8), (byte)sequence, 0, 0, 0, 0, 0, 0, 0, 7, 1, 2, 3];
        var packets = new ushort[] { 65534, 65535, 0, 1 }.Select(n => send.Protect(Packet(n))).ToArray();
        // The first packet after the wrap arrives before the last one before it.
        var opened = new[] { 0, 2, 1, 3 }.Select(i => receive.Unprotect(packets[i])).ToArray();
        Assert.Equal([65534L, 65536, 65535, 65537], opened.Select(p => p!.Index));
        Assert.All(opened, p => Assert.Equal([1, 2, 3], p!.Payload));
        packets[3][13] ^= 1;
        Assert.Null(receive.Unprotect(packets[3]));
        Assert.Null(receive.Unprotect(new byte[5]));
    }

    [Fact]
    public void StunAcceptsTheRfc5769ResponseOnlyWithItsPassword()
    {
        var response = Convert.FromHexString("0101003C2112A442B7E7A701BC34D686FA87DFAE8022000B7465737420766563746F7220"
            + "002000080001A147E112A643000800142B91F599FD9E90C38C7489F92AF9BA53F06BE7D780280004C07D4C96");
        Assert.True(Stun.IsStun(response));
        Assert.True(Stun.Verify(response, "VOkJxbRl1RmTxUk/WvJxBt"));
        Assert.False(Stun.Verify(response, "wrong"));
        var request = Stun.Request(new byte[12], "remote:local", "password", 1, select: true);
        Assert.True(Stun.Verify(request, "password"));
        Assert.Equal(request.Length - 20, request[2] << 8 | request[3]);
        Assert.False(Stun.Verify(request.AsSpan(0, 20), "password"));
    }

    [Fact]
    public void TheAnswerKeepsOnlyReachableUdpAddresses()
    {
        var fingerprint = string.Join(':', Enumerable.Repeat("AB", 32));
        var sdp = $"v=0\r\na=fingerprint:sha-256 {fingerprint}\r\na=ice-ufrag:user\r\na=ice-pwd:secret\r\n"
            + "a=candidate:1 1 udp 2130706431 192.0.2.1 3478 typ host ufrag user\r\n"
            + "a=candidate:2 1 tcp 1671430143 192.0.2.2 443 typ host tcptype passive\r\n"
            + "a=candidate:3 1 udp 2130706431 2001:db8::1 3478 typ host\r\n";
        var answer = SdpAnswer.Parse(sdp);
        Assert.Equal(("user", "secret"), (answer.User, answer.Password));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 3478), Assert.Single(answer.Candidates));
        Assert.Throws<InvalidDataException>(() => SdpAnswer.Parse(sdp.Replace("a=fingerprint", "a=other")));
    }

    [Fact]
    public void LateAndMissingPacketsKeepTheAudioInStep()
    {
        var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var packets = Enumerable.Range(0, 20).Select(i =>
        {
            var data = new byte[1275];
            var tone = Enumerable.Range(i * 960, 960).Select(n => MathF.Sin(n * 0.05f) * 0.3f).ToArray();
            return new RtpPacket(1, i, 111, data[..encoder.Encode(tone, 960, data, data.Length)]);
        }).ToArray();
        var receiver = new OpusReceiver();
        // 4 and 5 are swapped, 10 is lost, and 15 arrives twice.
        var order = new[] { 0, 1, 2, 3, 5, 4, 6, 7, 8, 9, 11, 12, 13, 14, 15, 15, 16, 17, 18, 19 };
        Assert.Equal(20 * 960, order.SelectMany(i => receiver.Add(packets[i])).Sum(a => a.Length));
        var phone = new OpusReceiver(16000);
        var blocks = order.SelectMany(i => phone.Add(packets[i], unchecked((uint)(i - 3) * 960), 100 + i)).ToArray();
        Assert.Equal(20, blocks.Length);
        for (int i = 0; i < blocks.Length; i++)
        {
            Assert.Equal(320, blocks[i].Samples.Length);
            Assert.Equal(unchecked((uint)(i - 3) * 960), blocks[i].Timestamp);
            Assert.Equal(i == 10 ? 111 : 100 + i, blocks[i].Arrival);
        }
    }
}
