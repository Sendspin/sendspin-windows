// <copyright file="RenderPhaseCorrectorTests.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using Sendspin.SDK.Audio;
using Sendspin.SDK.Models;
using Sendspin.SDK.Synchronization;
using Sendspin.Windows.Services.Audio;
using Xunit;
using Xunit.Abstractions;

namespace Sendspin.Windows.Services.Tests.Audio;

/// <summary>
/// The sync time handed to the SDK must not depend on which side of the audio engine's pass a
/// render callback lands.
/// </summary>
/// <remarks>
/// The device model is NAudio's event-driven <c>WasapiOut</c> loop: fill the buffer, start the
/// device, then on every engine event top up whatever the padding says is free. It drives the
/// real <see cref="TimedAudioBuffer"/> through <see cref="SyncCorrectedSampleSource"/>, as
/// <c>WasapiAudioPlayer</c> does, so the assertions are on the SDK's response and on where the
/// audio is at the device.
/// </remarks>
public class RenderPhaseCorrectorTests
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int SamplesPerMs = SampleRate * Channels / 1000;
    private const long PeriodMicros = 10_000;

    private readonly ITestOutputHelper _output;

    public RenderPhaseCorrectorTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// The control. On the wall clock alone, callbacks moving to the other side of the engine's
    /// pass and back make the SDK resynchronise twice, one period each way — the field symptom.
    /// Without it the tests below could pass because the model stopped producing the artefact.
    /// </summary>
    [Fact]
    public void Control_OnTheWallClockAlone_AShiftOfOnePeriodIsResynchronisedBothWays()
    {
        using var player = new EventDrivenPlayer(corrected: false);
        player.Run(milliseconds: 2_000);
        var before = player.Buffer.GetStats();
        var settled = player.TrueLatenessMicros();

        player.WakeBeforeEnginePass = true;
        player.Run(milliseconds: 300);
        var during = player.TrueLatenessMicros() - settled;

        player.WakeBeforeEnginePass = false;
        player.Run(milliseconds: 300);

        var after = player.Buffer.GetStats();
        _output.WriteLine(
            $"hard syncs {after.HardSyncCount - before.HardSyncCount}, " +
            $"dropped {(after.SamplesDroppedForSync - before.SamplesDroppedForSync) / (double)SamplesPerMs:F1} ms, " +
            $"inserted {(after.SamplesInsertedForSync - before.SamplesInsertedForSync) / (double)SamplesPerMs:F1} ms, " +
            $"audio moved {during / 1000.0:F1} ms while shifted");

        Assert.Equal(2, after.HardSyncCount - before.HardSyncCount);
        Assert.InRange((after.SamplesDroppedForSync - before.SamplesDroppedForSync) / (double)SamplesPerMs, 9, 11);
        Assert.InRange((after.SamplesInsertedForSync - before.SamplesInsertedForSync) / (double)SamplesPerMs, 9, 11);
        Assert.InRange(during, -11_000, -9_000);
    }

    /// <summary>
    /// The same shifts, repeated for half a minute, with the corrector: nothing is resynchronised
    /// and the audio does not move at the device.
    /// </summary>
    [Theory]
    [InlineData(480, 1)] // 10 ms period, position clock reporting to the frame.
    [InlineData(480, 128)] // Position clock in 128-frame steps, as the interface in the field has.
    [InlineData(512, 1)] // A 10.67 ms period.
    [InlineData(240, 1)] // A 5 ms period.
    public void CallbacksShiftingByAPeriod_DoNotMoveTheAudio(int periodFrames, int positionStepFrames)
    {
        using var player = new EventDrivenPlayer(corrected: true, periodFrames, positionStepFrames);
        player.Run(milliseconds: 2_000);
        Assert.True(player.Corrector!.IsEngaged, "the corrector never took a reference");

        var before = player.Buffer.GetStats();
        var settled = player.TrueLatenessMicros();
        var worstMove = 0L;
        var worstError = 0.0;

        for (var cycle = 0; cycle < 50; cycle++)
        {
            player.WakeBeforeEnginePass = cycle % 2 == 0;
            for (var step = 0; step < 30; step++)
            {
                player.Run(milliseconds: 10);
                worstMove = Math.Max(worstMove, Math.Abs(player.TrueLatenessMicros() - settled));
                worstError = Math.Max(worstError, Math.Abs(player.Buffer.SmoothedSyncErrorMicroseconds));
            }
        }

        var after = player.Buffer.GetStats();
        _output.WriteLine(
            $"shifts seen {player.Corrector.ShiftCount}, hard syncs {after.HardSyncCount - before.HardSyncCount}, " +
            $"worst move at the device {worstMove / 1000.0:F2} ms, worst smoothed error {worstError / 1000.0:F2} ms");

        Assert.Equal(50, player.Corrector.ShiftCount);
        Assert.Equal(before.HardSyncCount, after.HardSyncCount);
        Assert.Equal(before.SamplesDroppedForSync, after.SamplesDroppedForSync);
        Assert.Equal(before.SamplesInsertedForSync, after.SamplesInsertedForSync);
        Assert.True(worstMove < 1_000, $"the audio moved {worstMove / 1000.0:F2} ms at the device");
        Assert.True(worstError < 1_000, $"the SDK saw a {worstError / 1000.0:F2} ms error");
    }

    /// <summary>
    /// The corrector must not hide what is real: a device that takes nothing for 20 ms has put
    /// the audio 20 ms late, and the SDK still has to see that and close it in one step.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public void AGenuineDeviceStall_IsStillSeenAndClosed(int positionStepFrames)
    {
        using var player = new EventDrivenPlayer(corrected: true, positionStepFrames: positionStepFrames);
        player.Run(milliseconds: 2_000);
        var before = player.Buffer.GetStats();
        var settled = player.TrueLatenessMicros();

        player.DeviceStall(periods: 2);
        var stalled = player.TrueLatenessMicros() - settled;
        player.Run(milliseconds: 1_000);

        var after = player.Buffer.GetStats();
        var residual = player.TrueLatenessMicros() - settled;
        _output.WriteLine(
            $"late by {stalled / 1000.0:F1} ms after the stall, {residual / 1000.0:F2} ms a second later, " +
            $"hard syncs {after.HardSyncCount - before.HardSyncCount}");

        Assert.InRange(stalled, 19_000, 21_000);
        Assert.Equal(1, after.HardSyncCount - before.HardSyncCount);
        Assert.InRange((after.SamplesDroppedForSync - before.SamplesDroppedForSync) / (double)SamplesPerMs, 19, 21);
        Assert.InRange(residual, -1_000, 1_000);
    }

    /// <summary>
    /// A position clock that steps by as much as the device period cannot place a callback, and
    /// guessing would manufacture the shifts this exists to remove. The corrector must decline.
    /// </summary>
    [Fact]
    public void APositionClockAsCoarseAsThePeriod_IsNeverTrusted()
    {
        using var player = new EventDrivenPlayer(corrected: true, positionStepFrames: 512);
        player.Run(milliseconds: 30_000);

        Assert.False(player.Corrector!.IsEngaged);
        Assert.Equal(0, player.Corrector.ShiftCount);
        Assert.Equal(0, player.Buffer.GetStats().HardSyncCount);
    }

    [Fact]
    public void BeforeTheQueueSettles_NothingIsCorrected()
    {
        var corrector = new RenderPhaseCorrector(PeriodMicros);

        // The position clock starting up: the queue climbs for the first few callbacks.
        Assert.Equal(0, corrector.Correct(null));
        Assert.Equal(0, corrector.Correct(110_000));
        Assert.Equal(0, corrector.Correct(120_000));
        Assert.Equal(0, corrector.Correct(135_000));
        Assert.False(corrector.IsEngaged);
    }

    [Fact]
    public void ACallbackLandingAPeriodLate_IsMovedBackByThatPeriod_AndReturnedWhenItRecovers()
    {
        var corrector = Engaged(queuedMicros: 135_000);

        // A later callback finds the device a period further on: one period less queued.
        Assert.Equal(-PeriodMicros, corrector.Correct(125_000));
        Assert.Equal(-PeriodMicros, corrector.Correct(125_400));
        Assert.Equal(0, corrector.Correct(135_000));
        Assert.Equal(2, corrector.ShiftCount);
    }

    [Fact]
    public void SettledOnTheLateSide_TheEarlySideIsMovedForward()
    {
        var corrector = Engaged(queuedMicros: 125_000);

        Assert.Equal(PeriodMicros, corrector.Correct(135_000));
        Assert.Equal(0, corrector.Correct(125_000));
    }

    [Fact]
    public void TheTwoSidesNeedNotBeAWholePeriodApart()
    {
        var corrector = Engaged(queuedMicros: 135_000);

        // Measured on hardware: 0.85 of a period between the sides, under ±0.15 of clock steps.
        Assert.Equal(-PeriodMicros, corrector.Correct(127_500));
        Assert.Equal(-PeriodMicros, corrector.Correct(125_000));
        Assert.Equal(0, corrector.Correct(133_500));
    }

    [Fact]
    public void PositionClockSteps_WithinThePeriod_DoNotToggleTheCorrection()
    {
        var corrector = Engaged(queuedMicros: 135_000);

        // ±1.5 ms of reporting granularity, and a callback 5 ms late: neither is a period.
        foreach (var queued in new long[] { 133_500, 136_500, 134_000, 130_000, 135_500 })
        {
            Assert.Equal(0, corrector.Correct(queued));
        }

        Assert.Equal(0, corrector.ShiftCount);
    }

    [Fact]
    public void AnUnreadablePositionClock_LeavesTheCorrectionWhereItWas()
    {
        var corrector = Engaged(queuedMicros: 135_000);
        corrector.Correct(125_000);

        Assert.Equal(-PeriodMicros, corrector.Correct(null));
    }

    [Fact]
    public void AQueueFurtherThanAPeriodFromWhereItSettled_StartsTheTrackerAgain()
    {
        var corrector = Engaged(queuedMicros: 135_000);

        // The stream restarted: the position clock is back at zero and the queue reads seconds.
        Assert.Equal(0, corrector.Correct(4_135_000));
        Assert.False(corrector.IsEngaged);

        Settle(corrector, 4_135_000);
        Assert.Equal(-PeriodMicros, corrector.Correct(4_125_000));
    }

    [Fact]
    public void APositionClockThatKeepsStepping_IsGivenUpOn()
    {
        var corrector = new RenderPhaseCorrector(PeriodMicros);

        // Settles, then jumps by seconds, over and over: each jump would otherwise cost a restart
        // and risk a correction built on a clock that cannot be relied on.
        for (var jump = 0; jump < 20; jump++)
        {
            for (var i = 0; i < 40; i++)
            {
                corrector.Correct(135_000 + (jump * 1_000_000L));
            }
        }

        Assert.False(corrector.IsEngaged);
        Assert.Equal(0, corrector.Correct(125_000 + (19 * 1_000_000L)));
    }

    [Fact]
    public void WithNoDevicePeriod_NothingIsCorrected()
    {
        var corrector = new RenderPhaseCorrector(devicePeriodMicroseconds: 0);
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(0, corrector.Correct(i % 2 == 0 ? 135_000 : 125_000));
        }

        Assert.False(corrector.IsEngaged);
    }

    [Fact]
    public void QueuedThroughRead_IsAudioHandedOverLessTheDevicePositionCarriedForwardToNow()
    {
        // 1.5 s handed over. The device was at 1.4 s when asked, 2 ms ago: 98 ms queued.
        var queued = RenderPhaseCorrector.QueuedThroughReadMicroseconds(
            framesThroughRead: 72_000,
            sampleRate: 48_000,
            position: 537_600,
            frequency: 384_000,
            positionQpc100Ns: 50_000_000,
            nowQpc100Ns: 50_020_000);

        Assert.Equal(98_000, queued);
    }

    [Fact]
    public void QueuedThroughRead_IsUnknownUntilThePositionClockStarts()
    {
        Assert.Null(RenderPhaseCorrector.QueuedThroughReadMicroseconds(4_800, 48_000, position: 0, 384_000, 1, 1));
        Assert.Null(RenderPhaseCorrector.QueuedThroughReadMicroseconds(4_800, 48_000, 1_000, frequency: 0, 1, 1));
        Assert.Null(RenderPhaseCorrector.QueuedThroughReadMicroseconds(4_800, sampleRate: 0, 1_000, 384_000, 1, 1));
    }

    private static RenderPhaseCorrector Engaged(long queuedMicros)
    {
        var corrector = new RenderPhaseCorrector(PeriodMicros);
        Settle(corrector, queuedMicros);
        return corrector;
    }

    private static void Settle(RenderPhaseCorrector corrector, long queuedMicros)
    {
        for (var i = 0; i < 40 && !corrector.IsEngaged; i++)
        {
            corrector.Correct(queuedMicros);
        }

        Assert.True(corrector.IsEngaged);
    }

    /// <summary>
    /// NAudio's event-driven <c>WasapiOut</c> loop against a modelled shared-mode device. The
    /// engine takes one period per pass; frames taken are heard a fixed latency later, and the
    /// position clock reports that, in steps.
    /// </summary>
    private sealed class EventDrivenPlayer : IDisposable
    {
        private const int BufferFrames = 4_800;
        private const int ChunkMs = 20;
        private const long ServerT0 = 1_000_000;
        private const long LocalT0 = 9_000_000_000_000;

        /// <summary>From the engine taking a frame to the position clock counting it.</summary>
        private const long DeviceLatencyMicros = 35_000;

        private readonly float[] _chunk = new float[ChunkMs * SamplesPerMs];
        private readonly float[] _fill = new float[BufferFrames * Channels];
        private readonly FixedClock _clock = new FixedClock(ServerT0 - LocalT0);
        private readonly SyncCorrectedSampleSource _source;
        private readonly int _periodFrames;
        private readonly int _positionStepFrames;

        private long _wallNow = LocalT0;
        private long _writeServerTs = ServerT0;
        private long _pass;
        private long _passesStalled;
        private long _queuedFrames;
        private long _framesThroughRead;
        private uint _rng = 0x9E3779B9;

        public EventDrivenPlayer(bool corrected, int periodFrames = 480, int positionStepFrames = 1)
        {
            _periodFrames = periodFrames;
            _positionStepFrames = positionStepFrames;
            Corrector = corrected ? new RenderPhaseCorrector(PassMicros(1)) : null;

            Buffer = new TimedAudioBuffer(
                new AudioFormat { Codec = "pcm", SampleRate = SampleRate, Channels = Channels },
                _clock,
                bufferCapacityMs: 5_000);
            Array.Fill(_chunk, 0.25f);

            _source = new SyncCorrectedSampleSource(Buffer, SyncTime);

            // WasapiOut fills the whole buffer once, then starts the device.
            PumpProducer();
            Fill(BufferFrames);
        }

        public TimedAudioBuffer Buffer { get; }

        public RenderPhaseCorrector? Corrector { get; }

        /// <summary>
        /// Whether the callback reads the padding before the engine's pass is reflected in it.
        /// It then finds the buffer as the previous pass left it, and tops up one period behind.
        /// </summary>
        public bool WakeBeforeEnginePass { get; set; }

        public void Run(int milliseconds)
        {
            var until = _wallNow + (milliseconds * 1000L);
            while (LocalT0 + PassMicros(_pass + 1) <= until)
            {
                var passAt = LocalT0 + PassMicros(++_pass);
                if (WakeBeforeEnginePass)
                {
                    _wallNow = passAt - 100 - NextJitterMicros();
                    TopUp();
                    EnginePass();
                }
                else
                {
                    EnginePass();
                    _wallNow = passAt + 100 + NextJitterMicros();
                    TopUp();
                }
            }

            _wallNow = Math.Max(_wallNow, until);
        }

        /// <summary>
        /// The device takes nothing for <paramref name="periods"/> passes: no audio leaves, the
        /// position clock stands still, and no event wakes the render thread.
        /// </summary>
        public void DeviceStall(int periods)
        {
            _pass += periods;
            _passesStalled += periods;
            _wallNow = LocalT0 + PassMicros(_pass) + 100;
        }

        /// <summary>
        /// How late the audio is at the device against its schedule, up to a constant: when the
        /// frame at the read cursor will be taken by the engine, against when the server's clock
        /// says it should play. Independent of the time the SDK is given.
        /// </summary>
        public long TrueLatenessMicros()
        {
            var cursorServerTs = _writeServerTs - (long)(Buffer.BufferedMilliseconds * 1000);
            var takenAt = LocalT0 + PassMicros(_pass) + (_queuedFrames * 1_000_000L / SampleRate);
            return takenAt - _clock.ServerToClientTime(cursorServerTs);
        }

        public void Dispose()
        {
            _source.Dispose();
            Buffer.Dispose();
        }

        private long PassMicros(long passes) => passes * _periodFrames * 1_000_000L / SampleRate;

        /// <summary>What <c>WasapiAudioPlayer.GetSyncTimeMicroseconds</c> returns.</summary>
        private long SyncTime() => _wallNow + (Corrector?.Correct(QueuedThroughRead()) ?? 0);

        private long? QueuedThroughRead()
        {
            // The device has played what the engine took a latency ago, and reports it in steps.
            var playingMicros = _wallNow - LocalT0 - DeviceLatencyMicros - PassMicros(_passesStalled);
            var position = Math.Max(0, playingMicros * SampleRate / 1_000_000);
            position -= position % _positionStepFrames;

            return RenderPhaseCorrector.QueuedThroughReadMicroseconds(
                _framesThroughRead,
                SampleRate,
                (ulong)position,
                SampleRate,
                positionQpc100Ns: 0,
                nowQpc100Ns: 0);
        }

        private void EnginePass() => _queuedFrames = Math.Max(0, _queuedFrames - _periodFrames);

        private void TopUp()
        {
            PumpProducer();
            var available = BufferFrames - _queuedFrames;
            if (available > 10)
            {
                Fill((int)available);
            }
        }

        private void Fill(int frames)
        {
            _framesThroughRead += frames;
            _source.Read(_fill, 0, frames * Channels);
            _queuedFrames += frames;
        }

        private void PumpProducer()
        {
            var serverNow = _wallNow + (ServerT0 - LocalT0);
            while (_writeServerTs < serverNow + 500_000)
            {
                Buffer.Write(_chunk, _writeServerTs);
                _writeServerTs += ChunkMs * 1000L;
            }
        }

        /// <summary>Thread wake latency: 0-400 µs, deterministically.</summary>
        private long NextJitterMicros()
        {
            _rng ^= _rng << 13;
            _rng ^= _rng >> 17;
            _rng ^= _rng << 5;
            return _rng % 400;
        }
    }

    /// <summary>A converged, drift-free clock.</summary>
    private sealed class FixedClock : IClockSynchronizer
    {
        private readonly long _offset;

        public FixedClock(long offsetMicroseconds) => _offset = offsetMicroseconds;

        public double OutputDelayMs { get; set; }

        public bool IsConverged => true;

        public bool HasMinimalSync => true;

        public long ServerToClientTime(long serverTime) => serverTime - _offset - (long)(OutputDelayMs * 1000);

        public long ServerToClientTimeUncompensated(long serverTime) => serverTime - _offset;

        public long ClientToServerTime(long clientTime) => clientTime + _offset;

        public void ProcessMeasurement(long t1, long t2, long t3, long t4)
        {
        }

        public void Reset()
        {
        }

        public ClockSyncStatus GetStatus() => new ClockSyncStatus { OffsetMicroseconds = _offset, IsConverged = true };
    }
}
