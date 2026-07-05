using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace RDPilot.Client.ViewModels;

internal sealed class ManagedFramePresenter : IDisposable
{
    private readonly object _frameLock = new();
    private readonly string _sessionTitle;
    private readonly Action<WriteableBitmap?> _setScreen;
    private readonly Action _requestRedraw;
    private readonly List<PendingFrame> _pendingFrames = new();
    private int _disposed;
    private WriteableBitmap? _screen;
    private bool _renderQueued;
    private long _lastPerfLogTicks = Stopwatch.GetTimestamp();
    private long _framesReceived;
    private long _framesRendered;
    private long _framesDropped;
    private long _bytesReceived;
    private double _queueDelayTotalMs;
    private double _queueDelayMaxMs;
    private double _copyTotalMs;
    private double _copyMaxMs;
    private double _uploadTotalMs;
    private double _uploadMaxMs;
    private long _lastInputTicks;
    private int _inputWaitingForFrame;
    private double _lastInputToFrameMs;
    private double _inputToFrameMaxMs;

    public ManagedFramePresenter(string sessionTitle, int width, int height, Action<WriteableBitmap?> setScreen, Action requestRedraw, bool initializeBitmap = true)
    {
        _sessionTitle = sessionTitle;
        _setScreen = setScreen;
        _requestRedraw = requestRedraw;
        if (initializeBitmap)
        {
            _screen = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _setScreen(_screen);
        }
    }

    public void EnqueueFrame(IntPtr data, int width, int height, int dirtyX, int dirtyY, int dirtyWidth, int dirtyHeight, int sourceStride)
    {
        if (IsDisposed || width <= 0 || height <= 0) return;

        if (dirtyWidth <= 0 || dirtyHeight <= 0)
        {
            dirtyX = 0;
            dirtyY = 0;
            dirtyWidth = width;
            dirtyHeight = height;
        }

        if (dirtyX < 0)
        {
            dirtyWidth += dirtyX;
            dirtyX = 0;
        }

        if (dirtyY < 0)
        {
            dirtyHeight += dirtyY;
            dirtyY = 0;
        }

        if (dirtyX >= width || dirtyY >= height || dirtyWidth <= 0 || dirtyHeight <= 0) return;

        if (dirtyX + dirtyWidth > width) dirtyWidth = width - dirtyX;
        if (dirtyY + dirtyHeight > height) dirtyHeight = height - dirtyY;

        var size = dirtyWidth * dirtyHeight * 4;
        var frame = ArrayPool<byte>.Shared.Rent(size);
        if (sourceStride <= 0) sourceStride = dirtyWidth * 4;
        var dirtyStride = dirtyWidth * 4;
        var copyStartTicks = Stopwatch.GetTimestamp();
        for (var row = 0; row < dirtyHeight; row++)
        {
            Marshal.Copy(IntPtr.Add(data, row * sourceStride), frame, row * dirtyStride, dirtyStride);
        }

        var receivedTicks = Stopwatch.GetTimestamp();
        var copyMs = ElapsedMilliseconds(copyStartTicks, receivedTicks);
        var shouldPostRender = false;

        lock (_frameLock)
        {
            _pendingFrames.Add(new PendingFrame(frame, width, height, dirtyX, dirtyY, dirtyWidth, dirtyHeight, receivedTicks));
            _framesReceived++;
            _bytesReceived += size;
            _copyTotalMs += copyMs;
            if (copyMs > _copyMaxMs) _copyMaxMs = copyMs;

            if (!_renderQueued)
            {
                _renderQueued = true;
                shouldPostRender = true;
            }
        }

        if (shouldPostRender)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(RenderPendingFrames);
        }
    }

    public void MarkInputSent()
    {
        Interlocked.Exchange(ref _lastInputTicks, Stopwatch.GetTimestamp());
        Interlocked.Exchange(ref _inputWaitingForFrame, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ClearPendingFrames();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private void RenderPendingFrames()
    {
        if (IsDisposed)
        {
            ClearPendingFrames();
            return;
        }

        List<PendingFrame> frames;
        lock (_frameLock)
        {
            frames = new List<PendingFrame>(_pendingFrames);
            _pendingFrames.Clear();
        }

        if (frames.Count == 0)
        {
            lock (_frameLock)
            {
                _renderQueued = false;
            }

            return;
        }

        var renderTicks = Stopwatch.GetTimestamp();

        try
        {
            if (IsDisposed) return;

            foreach (var frame in frames)
            {
                var queueDelayMs = ElapsedMilliseconds(frame.ReceivedTicks, renderTicks);

                if (_screen == null || _screen.PixelSize.Width != frame.Width || _screen.PixelSize.Height != frame.Height)
                {
                    _screen = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    _setScreen(_screen);
                }

                var uploadStartTicks = Stopwatch.GetTimestamp();
                using (var lockedBitmap = _screen.Lock())
                {
                    unsafe
                    {
                        fixed (byte* framePtr = frame.Data)
                        {
                            var sourceStride = frame.DirtyWidth * 4;
                            var destinationStride = lockedBitmap.RowBytes;
                            var destination = (byte*)lockedBitmap.Address.ToPointer() + frame.DirtyY * destinationStride + frame.DirtyX * 4;
                            for (var row = 0; row < frame.DirtyHeight; row++)
                            {
                                Buffer.MemoryCopy(framePtr + row * sourceStride, destination + row * destinationStride, sourceStride, sourceStride);
                            }
                        }
                    }
                }

                var uploadMs = ElapsedMilliseconds(uploadStartTicks, Stopwatch.GetTimestamp());
                _framesRendered++;
                _queueDelayTotalMs += queueDelayMs;
                if (queueDelayMs > _queueDelayMaxMs) _queueDelayMaxMs = queueDelayMs;
                _uploadTotalMs += uploadMs;
                if (uploadMs > _uploadMaxMs) _uploadMaxMs = uploadMs;
            }

            if (Interlocked.Exchange(ref _inputWaitingForFrame, 0) == 1)
            {
                var inputTicks = Interlocked.Read(ref _lastInputTicks);
                if (inputTicks != 0)
                {
                    _lastInputToFrameMs = ElapsedMilliseconds(inputTicks, renderTicks);
                    if (_lastInputToFrameMs > _inputToFrameMaxMs) _inputToFrameMaxMs = _lastInputToFrameMs;
                }
            }

            _requestRedraw();
            LogManagedPerfIfDue(Stopwatch.GetTimestamp());
        }
        finally
        {
            foreach (var frame in frames)
            {
                ArrayPool<byte>.Shared.Return(frame.Data);
            }
        }

        var shouldPostAgain = false;
        lock (_frameLock)
        {
            if (_pendingFrames.Count != 0) shouldPostAgain = true;
            else _renderQueued = false;
        }

        if (shouldPostAgain && !IsDisposed)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(RenderPendingFrames);
        }
    }

    private void LogManagedPerfIfDue(long nowTicks)
    {
        var elapsedMs = ElapsedMilliseconds(_lastPerfLogTicks, nowTicks);
        if (elapsedMs < 1000) return;

        var seconds = elapsedMs / 1000.0;
        var avgQueueMs = _framesRendered > 0 ? _queueDelayTotalMs / _framesRendered : 0.0;
        var avgCopyMs = _framesReceived > 0 ? _copyTotalMs / _framesReceived : 0.0;
        var avgUploadMs = _framesRendered > 0 ? _uploadTotalMs / _framesRendered : 0.0;
        Console.WriteLine(
            $"[PERF_UI] session={_sessionTitle} recv={_framesReceived / seconds:F1}/s render={_framesRendered / seconds:F1}/s drop={_framesDropped / seconds:F1}/s managedCopy={_bytesReceived / 1048576.0 / seconds:F1} MiB/s queueAvg={avgQueueMs:F1}ms queueMax={_queueDelayMaxMs:F1}ms copyAvg={avgCopyMs:F2}ms copyMax={_copyMaxMs:F2}ms uploadAvg={avgUploadMs:F2}ms uploadMax={_uploadMaxMs:F2}ms inputNextFrame={_lastInputToFrameMs:F1}ms inputMax={_inputToFrameMaxMs:F1}ms");

        _lastPerfLogTicks = nowTicks;
        _framesReceived = 0;
        _framesRendered = 0;
        _framesDropped = 0;
        _bytesReceived = 0;
        _queueDelayTotalMs = 0;
        _queueDelayMaxMs = 0;
        _copyTotalMs = 0;
        _copyMaxMs = 0;
        _uploadTotalMs = 0;
        _uploadMaxMs = 0;
        _inputToFrameMaxMs = 0;
    }

    private static double ElapsedMilliseconds(long startTicks, long endTicks)
    {
        return (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;
    }

    private void ClearPendingFrames()
    {
        lock (_frameLock)
        {
            foreach (var frame in _pendingFrames)
            {
                ArrayPool<byte>.Shared.Return(frame.Data);
            }

            _pendingFrames.Clear();
            _renderQueued = false;
        }
    }

    private sealed record PendingFrame(byte[] Data, int Width, int Height, int DirtyX, int DirtyY, int DirtyWidth, int DirtyHeight, long ReceivedTicks);
}
