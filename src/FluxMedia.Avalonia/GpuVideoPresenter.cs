using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using FluxMedia.Core.Models;

namespace FluxMedia.Avalonia;

/// <summary>
/// 在 UI 线程按顺序提交不同的 GPU 图像，并管理导入资源。
/// </summary>
internal sealed class GpuVideoPresenter : IAsyncDisposable
{
    /// <summary>
    /// 显示端最多保留的导入图像数。
    /// </summary>
    private const int MaximumCachedImages = 8;

    /// <summary>
    /// 提交与释放共享同一边界，避免释放在途图像。
    /// </summary>
    internal const int MaxPending = 2;
    private readonly SemaphoreSlim _submissionGate = new(MaxPending, MaxPending);
    private readonly HashSet<nint> _pending = new();

    /// <summary>
    /// 合成器绘制表面。
    /// </summary>
    private readonly CompositionDrawingSurface _surface;

    /// <summary>
    /// 合成器 GPU 互操作接口。
    /// </summary>
    private readonly ICompositionGpuInterop _interop;

    /// <summary>
    /// 共享句柄对应的导入图像和最近使用顺序。
    /// </summary>
    private readonly Dictionary<nint, (ICompositionImportedGpuImage Image, long Use)> _images = new();

    /// <summary>
    /// 决定缓存淘汰顺序。
    /// </summary>
    private long _imageUse;

    /// <summary>
    /// 释放开始后拒绝新提交。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 绑定合成器表面与导入接口。
    /// </summary>
    public GpuVideoPresenter(CompositionDrawingSurface surface, ICompositionGpuInterop interop)
    {
        _surface = surface;
        _interop = interop;
        SupportsD3D11SharedTexture = interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle);
        SupportsVulkanOpaqueFileDescriptor = interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor);
    }

    /// <summary>
    /// 当前绘制表面，清空后可重新显示。
    /// </summary>
    public CompositionDrawingSurface Surface => _surface;

    /// <summary>
    /// 是否支持 D3D11 共享纹理。
    /// </summary>
    public bool SupportsD3D11SharedTexture { get; }

    /// <summary>
    /// 是否支持 Vulkan 不透明文件描述符。
    /// </summary>
    public bool SupportsVulkanOpaqueFileDescriptor { get; }

    /// <summary>
    /// 显示设备的适配器标识。
    /// </summary>
    public byte[]? AdapterLuid => _interop.DeviceLuid;

    /// <summary>
    /// 每个纹理的租约和导入资源保留到合成器完成对应的提交。
    /// </summary>
    public async Task PresentAsync(GpuVideoSurface surface)
    {
        await _submissionGate.WaitAsync();
        nint? pending = null;
        ICompositionImportedGpuImage? retired = null;
        try
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GpuVideoPresenter));
            if (surface is not D3D11SharedTextureSurface texture)
                throw new NotSupportedException($"Unsupported GPU surface: {surface.Kind}");
            if (!SupportsD3D11SharedTexture)
                throw new NotSupportedException("The active Avalonia compositor cannot import D3D11 global shared handles.");

            if (!_pending.Add(texture.SharedHandle))
                throw new InvalidOperationException("GPU texture already in use.");
            pending = texture.SharedHandle;
            if (_images.TryGetValue(texture.SharedHandle, out var entry) && entry.Image.IsLost)
            {
                _images.Remove(texture.SharedHandle);
                retired = entry.Image;
                entry = default;
            }
            if (entry.Image is null)
            {
                if (_images.Count >= MaximumCachedImages)
                {
                    var oldest = _images.Where(pair => !_pending.Contains(pair.Key))
                        .Aggregate((left, right) => left.Value.Use < right.Value.Use ? left : right);
                    _images.Remove(oldest.Key);
                    retired = oldest.Value.Image;
                }
                var image = _interop.ImportImage(new PlatformHandle(texture.SharedHandle,
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
                    new PlatformGraphicsExternalImageProperties
                    {
                        Width = texture.Width,
                        Height = texture.Height,
                        Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                    });
                entry = (image, 0);
            }
            _images[texture.SharedHandle] = (entry.Image, ++_imageUse);
            await _surface.UpdateWithKeyedMutexAsync(entry.Image, texture.AcquireKey, texture.ReleaseKey);
        }
        finally
        {
            // 提交前不能异步等待缓存淘汰，否则后来的帧可能先进入合成队列。
            try
            {
                if (retired is not null) await retired.DisposeAsync();
            }
            finally
            {
                if (pending is { } handle) _pending.Remove(handle);
                _submissionGate.Release();
            }
        }
    }

    /// <summary>
    /// 等待在途提交结束，再尝试释放所有导入图像和表面。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        for (var i = 0; i < MaxPending; i++)
            await _submissionGate.WaitAsync();
        try
        {
            var errors = new List<Exception>();
            foreach (var image in _images.Values)
            {
                try
                {
                    await image.Image.DisposeAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            _images.Clear();
            try
            {
                _surface.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
            if (errors.Count != 0)
                throw new AggregateException("GPU 显示资源释放失败。", errors);
        }
        finally
        {
            _submissionGate.Release(MaxPending);
        }
    }
}
