using Faber.Drivers.Bambu;

namespace Faber.Tests;

public sealed class RtcpReceiverTests
{
    [Fact]
    public void Reports_packet_loss_and_sender_times_across_rtp_wrap()
    {
        var clock = new RtspClock();
        var receiver = new RtcpReceiver(clock);
        Assert.Null(receiver.CreateReport(5));
        receiver.ObserveControl(Convert.FromHexString("80C80006000000020123456789ABCDEF000000000000000000000000"));
        receiver.ObserveVideo(Convert.FromHexString("80E2FFFF00000000000000026501"), 98);
        clock.Advance(TimeSpan.FromSeconds(1));
        receiver.ObserveVideo(Convert.FromHexString("80E2000100015F90000000024102"), 98);
        clock.Advance(TimeSpan.FromSeconds(1));

        // One packet lost out of three. The two arrivals have identical relative transit time.
        var report = receiver.CreateReport(5);
        Assert.NotNull(report);
        Assert.Equal("550000010001000100000000456789AB00020000", Convert.ToHexString(report[16..36]));
        receiver.ObserveVideo(Convert.FromHexString("80E200020002BF20000000024103"), 98);
        Assert.Equal<byte>([0, 0, 0, 1], receiver.CreateReport(5)![16..20]);
    }
}
