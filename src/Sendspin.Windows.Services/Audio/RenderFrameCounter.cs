// <copyright file="RenderFrameCounter.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using NAudio.Wave;

namespace Sendspin.Windows.Services.Audio;

/// <summary>
/// The outermost provider in the output chain: counts the frames the device has asked for and
/// passes each request through.
/// </summary>
/// <remarks>
/// The count moves before the request is served, so a read from inside the chain while it is in
/// progress sees everything the device will hold once it returns. The chain always fills the
/// whole request, which is what makes that known up front.
/// </remarks>
internal sealed class RenderFrameCounter : ISampleProvider
{
    private readonly ISampleProvider _source;
    private long _framesThroughCurrentRead;

    /// <summary>
    /// Initializes a new instance of the <see cref="RenderFrameCounter"/> class.
    /// </summary>
    /// <param name="source">The chain the device's requests are passed to.</param>
    public RenderFrameCounter(ISampleProvider source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
    }

    /// <inheritdoc/>
    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>
    /// Gets the frames requested so far, including the whole of a request still being served.
    /// </summary>
    public long FramesThroughCurrentRead => Volatile.Read(ref _framesThroughCurrentRead);

    /// <inheritdoc/>
    public int Read(float[] buffer, int offset, int count)
    {
        Volatile.Write(ref _framesThroughCurrentRead, _framesThroughCurrentRead + (count / WaveFormat.Channels));
        return _source.Read(buffer, offset, count);
    }
}
