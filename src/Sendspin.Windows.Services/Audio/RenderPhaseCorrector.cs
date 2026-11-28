// <copyright file="RenderPhaseCorrector.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

namespace Sendspin.Windows.Services.Audio;

/// <summary>
/// Removes the device period a render callback landed in from the wall-clock sync time.
/// </summary>
/// <remarks>
/// <para>
/// The SDK measures sync as wall-clock time at the callback against audio handed over. NAudio's
/// event-driven <c>WasapiOut</c> tops the device buffer up by what WASAPI's padding counter says
/// is free, and that counter moves in whole device periods as the event fires. Callbacks settle
/// on either side of that step and move between them: the same top-up then happens one period
/// later or earlier while the audio leaves the device on schedule. Measured raw, that is a sync
/// error of one period, which the SDK resynchronises, and resynchronises back.
/// </para>
/// <para>
/// The device position clock (<c>IAudioClock</c>) does not depend on when the buffer was topped
/// up. Audio handed over less device position — the queue — falls by a period when the callback's
/// wall-clock time rises by one, and holds through a real stall, so it tells the two apart. The
/// position clock is too coarse on real drivers to apply directly; it is used only to decide
/// which period a callback landed in, and the wall clock is shifted by whole periods.
/// </para>
/// <para>
/// Not thread-safe: one instance per output, used from its render thread.
/// </para>
/// </remarks>
public sealed class RenderPhaseCorrector
{
    /// <summary>Consecutive readings that must agree before a reference is taken.</summary>
    private const int SettleReadings = 32;

    /// <summary>Fraction of a period the readings may spread over while settling.</summary>
    private const double SettleSpread = 0.5;

    /// <summary>
    /// Fraction of a period a reading must move before the callback has changed period. The two
    /// sides sit slightly under a period apart (0.85 to 1.0 measured), less the clock's own steps.
    /// </summary>
    private const double ShiftThreshold = 0.6;

    /// <summary>Per-reading rate at which the reference follows slow change in the queue.</summary>
    private const double ReferenceTracking = 1.0 / 512;

    /// <summary>Restarts after which the position clock is not trusted again for this output.</summary>
    private const int MaxRestarts = 8;

    private readonly long _periodMicros;

    private int _settleCount;
    private long _settleMin;
    private long _settleMax;
    private double _referenceMicros;
    private int _periods;
    private int _restarts;

    /// <summary>
    /// Initializes a new instance of the <see cref="RenderPhaseCorrector"/> class.
    /// </summary>
    /// <param name="devicePeriodMicroseconds">
    /// The period the audio engine services the stream at. Zero or less disables the corrector.
    /// </param>
    public RenderPhaseCorrector(long devicePeriodMicroseconds)
    {
        _periodMicros = devicePeriodMicroseconds;
    }

    /// <summary>Gets a value indicating whether a reference is held and shifts are corrected.</summary>
    public bool IsEngaged { get; private set; }

    /// <summary>Gets a value indicating whether the last <see cref="Correct"/> call took the
    /// reference (one-shot edge flag, for logging).</summary>
    public bool JustEngaged { get; private set; }

    /// <summary>Gets the number of times callbacks have moved from one period to another.</summary>
    public long ShiftCount { get; private set; }

    /// <summary>
    /// Audio queued ahead of the device position, counting everything handed over through the
    /// end of the request in progress.
    /// </summary>
    /// <param name="framesThroughRead">Frames handed over, including the current request.</param>
    /// <param name="sampleRate">The rate <paramref name="framesThroughRead"/> is counted in.</param>
    /// <param name="position">The device position, in <paramref name="frequency"/> units.</param>
    /// <param name="frequency">Units of <paramref name="position"/> per second.</param>
    /// <param name="positionQpc100Ns">Performance-counter time of the position, in 100 ns units.</param>
    /// <param name="nowQpc100Ns">Performance-counter time now, in 100 ns units.</param>
    /// <returns>
    /// The queue in microseconds, or <see langword="null"/> before the position clock has started.
    /// </returns>
    public static long? QueuedThroughReadMicroseconds(
        long framesThroughRead,
        int sampleRate,
        ulong position,
        ulong frequency,
        ulong positionQpc100Ns,
        long nowQpc100Ns)
    {
        if (sampleRate <= 0 || frequency == 0 || position == 0)
        {
            return null;
        }

        var writtenMicros = framesThroughRead * 1_000_000.0 / sampleRate;
        var deviceMicros = (position * 1_000_000.0 / frequency)
            + ((nowQpc100Ns - (long)positionQpc100Ns) / 10.0);

        return (long)Math.Round(writtenMicros - deviceMicros);
    }

    /// <summary>
    /// Takes one reading of the queue and returns the adjustment for this callback's wall-clock
    /// time.
    /// </summary>
    /// <param name="queuedMicroseconds">
    /// <see cref="QueuedThroughReadMicroseconds"/> for this callback; <see langword="null"/> holds
    /// the adjustment where it was.
    /// </param>
    /// <returns>A whole number of device periods in microseconds; zero until engaged.</returns>
    public long Correct(long? queuedMicroseconds)
    {
        JustEngaged = false;

        if (_periodMicros <= 0 || _restarts > MaxRestarts || queuedMicroseconds is not { } queued)
        {
            return _periods * _periodMicros;
        }

        if (!IsEngaged)
        {
            Settle(queued);
            return 0;
        }

        var residual = queued - _referenceMicros - (_periods * _periodMicros);
        var threshold = _periodMicros * ShiftThreshold;

        if (residual < -threshold)
        {
            _periods--;
            residual += _periodMicros;
            ShiftCount++;
        }
        else if (residual > threshold)
        {
            _periods++;
            residual -= _periodMicros;
            ShiftCount++;
        }

        // Topping up to full keeps the queue within a period of where it settled. Further out,
        // the position clock restarted or stepped: start over rather than correct from it.
        if (Math.Abs(_periods) > 1 || Math.Abs(residual) > threshold)
        {
            Restart();
            return 0;
        }

        if (Math.Abs(residual) <= _periodMicros * 0.25)
        {
            _referenceMicros += residual * ReferenceTracking;
        }

        return _periods * _periodMicros;
    }

    private void Restart()
    {
        IsEngaged = false;
        _settleCount = 0;
        _periods = 0;
        _referenceMicros = 0;
        _restarts++;
    }

    /// <summary>
    /// Takes the middle of <see cref="SettleReadings"/> consecutive readings as the reference,
    /// once they sit within <see cref="SettleSpread"/> of a period. A position clock too coarse
    /// to place a callback never passes, and the wall clock is left alone.
    /// </summary>
    private void Settle(long queued)
    {
        if (_settleCount == 0)
        {
            _settleMin = queued;
            _settleMax = queued;
        }
        else
        {
            _settleMin = Math.Min(_settleMin, queued);
            _settleMax = Math.Max(_settleMax, queued);
        }

        if (_settleMax - _settleMin > _periodMicros * SettleSpread)
        {
            _settleCount = 1;
            _settleMin = queued;
            _settleMax = queued;
            return;
        }

        if (++_settleCount >= SettleReadings)
        {
            _referenceMicros = (_settleMin + _settleMax) / 2.0;
            IsEngaged = true;
            JustEngaged = true;
        }
    }
}
