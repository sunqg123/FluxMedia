using System.Runtime.InteropServices;

namespace FluxMedia.Playback.Internal.Audio;

/// <summary>系统 OpenAL 没有源延迟扩展时，在打开默认设备时估算 Core Audio 输出缓冲。</summary>
internal static unsafe class CoreAudioTiming
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Address
    {
        public uint Selector, Scope, Element;
    }

    [DllImport("/System/Library/Frameworks/CoreAudio.framework/CoreAudio")]
    private static extern int AudioObjectGetPropertyData(uint id, ref Address address, uint qualifierSize,
        IntPtr qualifier, ref uint size, void* result);

    private static bool Read<T>(uint device, uint property, uint scope, out T value) where T : unmanaged
    {
        var address = new Address { Selector = property, Scope = scope };
        var size = (uint)sizeof(T);
        T data = default;
        var status = AudioObjectGetPropertyData(device, ref address, 0, IntPtr.Zero, ref size, &data);
        value = data;
        return status == 0 && size == sizeof(T);
    }

    public static TimeSpan? TryRead()
    {
        const uint global = 0x676C6F62; // glob
        const uint output = 0x6F757470; // outp
        try
        {
            if (!Read(1, 0x644F7574, global, out uint id) || id == 0 || // dOut
                !Read(id, 0x6E737274, global, out double rate) || !(rate > 0) || // nsrt
                !Read(id, 0x6673697A, global, out uint frames)) return null; // fsiz
            Read(id, 0x6C746E63, output, out uint latency); // ltnc
            Read(id, 0x73616674, output, out uint safety); // saft
            var seconds = ((double)frames + latency + safety) / rate;
            return seconds > 0 && seconds < 5 ? TimeSpan.FromSeconds(seconds) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
