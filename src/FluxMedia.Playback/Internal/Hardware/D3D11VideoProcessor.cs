using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using static Silk.NET.Core.Native.SilkMarshal;
using D3DDevice = Silk.NET.Direct3D11.ID3D11Device;
using D3DDeviceContext = Silk.NET.Direct3D11.ID3D11DeviceContext;
using D3DTexture2D = Silk.NET.Direct3D11.ID3D11Texture2D;
using D3DVideoContext = Silk.NET.Direct3D11.ID3D11VideoContext;
using D3DVideoDevice = Silk.NET.Direct3D11.ID3D11VideoDevice;

namespace FluxMedia.Playback.Internal.Hardware;

/// <summary>
/// 将硬件解码帧转换为可共享的显示纹理。
/// </summary>
internal sealed unsafe class D3D11VideoProcessor : IDisposable
{
    /// <summary>
    /// 表面池上限。
    /// </summary>
    private const int SurfacePoolLimit = 4;
    // 保留每路最常用的一张归还纹理，其他空闲纹理共用上限，不能跨 D3D 设备出租。
    private const long ExtraIdleLimit = 128L * 1024 * 1024;
    private static long _extraIdleBytes;
    private readonly long _surfaceBytes;

    // FFmpeg 通常轮换同一解码纹理数组的不同切片。输入视图绑定到纹理和处理器，不能跨代复用。
    private readonly Dictionary<uint, ComPtr<ID3D11VideoProcessorInputView>> _inputs = new();
    private D3DTexture2D* _inputTexture;

    /// <summary>
    /// 设备。
    /// </summary>
    private readonly D3DDevice* _device;

    /// <summary>
    /// 设备上下文。
    /// </summary>
    private readonly D3DDeviceContext* _deviceContext;

    /// <summary>
    /// 视频设备。
    /// </summary>
    private readonly ComPtr<D3DVideoDevice> _videoDevice;

    /// <summary>
    /// 视频上下文。
    /// </summary>
    private readonly ComPtr<D3DVideoContext> _videoContext;

    /// <summary>
    /// 枚举器。
    /// </summary>
    private readonly ComPtr<ID3D11VideoProcessorEnumerator> _enumerator;

    /// <summary>
    /// 处理器。
    /// </summary>
    private readonly ComPtr<ID3D11VideoProcessor> _processor;

    /// <summary>
    /// 等待解码线程检查的归还纹理。
    /// </summary>
    private readonly Queue<D3D11SharedSurface> _available = new();

    /// <summary>
    /// 归还和销毁必须原子完成，避免资源在销毁后入池。
    /// </summary>
    private readonly object _surfaceSync = new();

    /// <summary>
    /// 宽度。
    /// </summary>
    private readonly int _width;

    /// <summary>
    /// 高度。
    /// </summary>
    private readonly int _height;

    /// <summary>
    /// 是否已释放资源。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 初始化 D3D11 视频处理器所需的状态和资源。
    /// </summary>
    public D3D11VideoProcessor(D3DDevice* device, D3DDeviceContext* deviceContext, int width, int height, double frameRate)
    {
        _device = device;
        _deviceContext = deviceContext;
        try
        {
            _videoDevice = device->QueryInterface<D3DVideoDevice>();
            _videoContext = deviceContext->QueryInterface<D3DVideoContext>();
            _surfaceBytes = checked((long)width * height * 4);
            _width = width;
            _height = height;

            var rate = Math.Max(1u, (uint)Math.Round(frameRate <= 0 ? 25 : frameRate));
            var content = new VideoProcessorContentDesc
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(rate, 1),
                InputWidth = (uint)width,
                InputHeight = (uint)height,
                OutputFrameRate = new Rational(rate, 1),
                OutputWidth = (uint)width,
                OutputHeight = (uint)height,
                Usage = VideoUsage.PlaybackNormal
            };

            ComPtr<ID3D11VideoProcessorEnumerator> enumerator = default;
            ThrowHResult(_videoDevice.CreateVideoProcessorEnumerator(&content, enumerator.GetAddressOf()));
            _enumerator = enumerator;

            ComPtr<ID3D11VideoProcessor> processor = default;
            ThrowHResult(_videoDevice.CreateVideoProcessor(_enumerator, 0, processor.GetAddressOf()));
            _processor = processor;
            _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// 将解码图像转换为显示格式。
    /// </summary>
    public D3D11GpuFrameOwner Convert(D3DTexture2D* inputTexture, uint arraySlice)
    {
        var surface = RentSurface();
        try
        {
            var stream = new VideoProcessorStream
            {
                Enable = new Bool32(true),
                PInputSurface = GetInputView(inputTexture, arraySlice)
            };
            ThrowHResult(_videoContext.VideoProcessorBlt(_processor, surface.OutputView, 0, 1, &stream));
            _deviceContext->Flush();
            surface.EndWrite();
            return new D3D11GpuFrameOwner(this, surface);
        }
        catch
        {
            // 写锁或转换失败的纹理直接销毁，不能再回到可用池。
            try
            {
                surface.CancelWrite();
            }
            finally
            {
                surface.Dispose();
            }
            throw;
        }
    }

    private ID3D11VideoProcessorInputView* GetInputView(D3DTexture2D* texture, uint slice)
    {
        if (_inputTexture != texture)
        {
            ReleaseInputViews();
            _inputTexture = texture;
        }
        if (_inputs.TryGetValue(slice, out var cached)) return cached.Handle;
        var description = new VideoProcessorInputViewDesc
        {
            ViewDimension = VpivDimension.Texture2D,
            Texture2D = new Tex2DVpiv(0, slice)
        };
        ComPtr<ID3D11VideoProcessorInputView> view = default;
        ThrowHResult(_videoDevice.CreateVideoProcessorInputView((ID3D11Resource*)texture, _enumerator, &description, view.GetAddressOf()));
        _inputs.Add(slice, view);
        return view.Handle;
    }

    private void ReleaseInputViews()
    {
        foreach (var input in _inputs.Values) input.Dispose();
        _inputs.Clear();
        _inputTexture = null;
    }

    /// <summary>
    /// 释放当前对象持有的资源。
    /// </summary>
    public void Dispose()
    {
        lock (_surfaceSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            while (_available.Count > 0)
                TakeSurface().Dispose();
        }
        ReleaseInputViews();
        _processor.Dispose();
        _enumerator.Dispose();
        _videoContext.Dispose();
        _videoDevice.Dispose();
    }

    /// <summary>
    /// 归还纹理，互斥锁由解码线程在租用时检查。
    /// </summary>
    internal void Return(D3D11SharedSurface surface)
    {
        lock (_surfaceSync)
        {
            if (!_disposed && _available.Count < SurfacePoolLimit && (_available.Count == 0 || TryReserveExtra()))
            {
                _available.Enqueue(surface);
                return;
            }
            surface.Dispose();
        }
    }

    private bool TryReserveExtra()
    {
        if (Interlocked.Add(ref _extraIdleBytes, _surfaceBytes) <= ExtraIdleLimit) return true;
        Interlocked.Add(ref _extraIdleBytes, -_surfaceBytes);
        return false;
    }

    private D3D11SharedSurface TakeSurface()
    {
        if (_available.Count > 1) Interlocked.Add(ref _extraIdleBytes, -_surfaceBytes);
        return _available.Dequeue();
    }

    /// <summary>
    /// 从纹理池租用可写的视频表面。
    /// </summary>
    private D3D11SharedSurface RentSurface()
    {
        while (true)
        {
            D3D11SharedSurface surface;
            lock (_surfaceSync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(D3D11VideoProcessor));
                if (_available.Count == 0)
                    break;

                surface = TakeSurface();
            }

            if (surface.TryBeginReuse())
            {
                return surface;
            }

            surface.Dispose();
        }
        var created = new D3D11SharedSurface(_device, _videoDevice, _enumerator, _width, _height);
        try
        {
            created.BeginWrite();
            return created;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }
}
