using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Tests;

public class FrameRateTests
{
    [Theory]
    [InlineData("60", 60, 1)]
    [InlineData("29.97", 30000, 1001)]
    [InlineData("23.976", 24000, 1001)]
    [InlineData("23.98", 24000, 1001)]
    [InlineData("59.94", 60000, 1001)]
    [InlineData("119.88", 120000, 1001)]
    [InlineData("30000/1001", 30000, 1001)]
    [InlineData("12.5", 25, 2)]
    [InlineData("25 fps", 25, 1)]
    public void Parses(string text, int num, int den)
    {
        var r = FrameRate.Parse(text);
        Assert.Equal(num, r.Numerator);
        Assert.Equal(den, r.Denominator);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("0")]
    [InlineData("1/0")]
    public void RejectsInvalid(string text) => Assert.False(FrameRate.TryParse(text, out _));

    [Fact]
    public void FrameIndexAndTicksAreConsistentOverLongDurations()
    {
        var r = new FrameRate(30000, 1001);
        const long f = 10_000_000;
        foreach (var n in new long[] { 0, 1, 2, 999, 30_000, 107_892, 10_000_000 })
        {
            var t = r.TicksForFrame(n, f);
            Assert.Equal(n, r.FrameIndexAt(t, f));
            Assert.Equal(n - 1, r.FrameIndexAt(t - 1, f));
        }
    }

    [Fact]
    public void FrameCountForDuration()
    {
        var r = FrameRate.Fps60;
        Assert.Equal(0, r.FrameCountForDuration(0, 1000));
        Assert.Equal(60, r.FrameCountForDuration(1000, 1000));
        Assert.Equal(61, r.FrameCountForDuration(1001, 1000));
    }

    [Fact]
    public void TimecodeBaseAndDropFrameSupport()
    {
        Assert.Equal(30, new FrameRate(30000, 1001).TimecodeBase);
        Assert.True(new FrameRate(30000, 1001).SupportsDropFrame);
        Assert.True(new FrameRate(60000, 1001).SupportsDropFrame);
        Assert.False(new FrameRate(24000, 1001).SupportsDropFrame);
        Assert.False(FrameRate.Fps30.SupportsDropFrame);
    }
}

public class TimecodeTests
{
    [Theory]
    [InlineData(0, "00:00:00;00")]
    [InlineData(1799, "00:00:59;29")]
    [InlineData(1800, "00:01:00;02")]
    [InlineData(17981, "00:09:59;29")]
    [InlineData(17982, "00:10:00;00")]
    [InlineData(107892, "01:00:00;00")]
    public void DropFrame2997KnownValues(long frames, string expected)
    {
        var tc = Timecode.FromFrameCount(frames, 30, dropFrame: true);
        Assert.Equal(expected, tc.ToString());
        Assert.Equal(frames, tc.ToFrameCount(30));
    }

    [Fact]
    public void DropFrame5994KnownValues()
    {
        Assert.Equal("00:01:00;04", Timecode.FromFrameCount(3600, 60, true).ToString());
        Assert.Equal("01:00:00;00", Timecode.FromFrameCount(215784, 60, true).ToString());
    }

    [Fact]
    public void DropFrameRoundTripsAcrossAnHour()
    {
        for (long f = 0; f < 120_000; f += 7)
            Assert.Equal(f, Timecode.FromFrameCount(f, 30, true).ToFrameCount(30));
    }

    [Fact]
    public void NonDropFrame()
    {
        var tc = Timecode.FromFrameCount(60 * 3600 * 10 + 61, 60, false);
        Assert.Equal("10:00:01:01", tc.ToString());
    }

    [Fact]
    public void WrapsAt24Hours()
    {
        Assert.Equal("00:00:00:05", Timecode.FromFrameCount(25L * 86400 + 5, 25, false).ToString());
    }

    [Fact]
    public void FromSecondsAlignsDifferentRatesOnWholeSeconds()
    {
        double origin = 14 * 3600 + 30 * 60 + 15; // 14:30:15
        Assert.Equal("14:30:15:00", Timecode.FromSeconds(origin, FrameRate.Fps60, false).ToString());
        Assert.Equal("14:30:15:00", Timecode.FromSeconds(origin, FrameRate.Fps30, false).ToString());
        Assert.Equal("14:30:15:00", Timecode.FromSeconds(origin, FrameRate.Fps25, false).ToString());
    }

    [Fact]
    public void FromSecondsAndToSecondsRoundTripForFractionalRates()
    {
        var r = new FrameRate(30000, 1001);
        var tc = Timecode.FromSeconds(36000, r, dropFrame: true);
        Assert.InRange(tc.ToSeconds(r), 36000 - 1 / r.Value, 36000 + 1e-6);
        // DF tracks real time to within ~3.6 ms/hour: 36000 s is frame 1,078,921.08 -> 10:00:00;01.
        Assert.Equal("10:00:00;01", tc.ToString());
    }

    [Theory]
    [InlineData("01:00:00:00", true)]
    [InlineData("01:00:00;00", true)]
    [InlineData("1:2:3:4", false)]
    [InlineData("25:00:00:00", false)]
    public void Parse(string text, bool ok) => Assert.Equal(ok, Timecode.TryParse(text, out _));
}

public class SessionClockTests
{
    [Fact]
    public void PlanOriginSnapsToNextWholeSecondWithLead()
    {
        var clock = new FakeClock { Now = 1_000_000 };
        var now = new DateTime(2026, 12, 18, 10, 0, 0, 700, DateTimeKind.Utc);
        var (ticks, utc) = SessionClock.PlanOrigin(clock, now, clock.Now, TimeSpan.FromMilliseconds(500), snapToSecond: true);
        Assert.Equal(new DateTime(2026, 12, 18, 10, 0, 2, DateTimeKind.Utc), utc);
        Assert.Equal(1_000_000 + 13_000_000, ticks); // 1.3 s later
    }

    [Fact]
    public void PlanOriginWithoutSnap()
    {
        var clock = new FakeClock();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, 123, DateTimeKind.Utc);
        var (ticks, utc) = SessionClock.PlanOrigin(clock, now, 0, TimeSpan.FromMilliseconds(250), false);
        Assert.Equal(now.AddMilliseconds(250), utc);
        Assert.Equal(2_500_000, ticks);
    }

    [Fact]
    public void TimecodeOriginModes()
    {
        var local = new DateTime(2026, 12, 18, 9, 15, 30);
        var s = new TimecodeSettings { Mode = TimecodeMode.TimeOfDay };
        Assert.Equal(9 * 3600 + 15 * 60 + 30, s.OriginSeconds(local, FrameRate.Fps30));
        s.Mode = TimecodeMode.Zero;
        Assert.Equal(0, s.OriginSeconds(local, FrameRate.Fps30));
        s.Mode = TimecodeMode.Custom;
        s.CustomStart = "01:00:00:15";
        Assert.Equal(3600.5, s.OriginSeconds(local, FrameRate.Fps30), 6);
    }
}
