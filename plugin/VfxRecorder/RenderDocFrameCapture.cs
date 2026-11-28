using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RoundTableStudio;

internal static class RenderDocFrameCapture
{
    private static readonly object ApiGate = new();
    private static int capturing;
    private static uint? outstandingIndex;

    internal static bool IsAvailable()
    {
        using var runtime = Runtime.TryOpen();
        return runtime != null;
    }

    internal static async Task<string> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref capturing, 1, 0) != 0)
            throw new InvalidOperationException("正在等待上一帧写入。");
        try
        {
            using var runtime = Runtime.TryOpen()
                ?? throw new InvalidOperationException("当前游戏进程没有可用的 RenderDoc 抓帧接口。");
            uint index = runtime.Count();
            if (runtime.IsCapturing() != 0)
                throw new InvalidOperationException("RenderDoc 正在录制另一帧，请在录制完成后重试。");
            // Cancellation stops our wait. RenderDoc may still complete the queued request.
            bool previousMayArrive = outstandingIndex == index;
            cancellationToken.ThrowIfCancellationRequested();
            runtime.Trigger();
            outstandingIndex = index;

            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(45))
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                uint count = runtime.Count();
                if (count == index) continue;
                if (previousMayArrive || count < index || count - index != 1)
                {
                    outstandingIndex = null;
                    throw new InvalidOperationException("收到的抓帧记录可能包含其他请求或迟到的帧。请让画面继续刷新，再点一次抓帧。");
                }
                string path = runtime.ReadPath(index);
                if (File.Exists(path))
                {
                    outstandingIndex = null;
                    return path;
                }
            }
            throw new TimeoutException("等待 45 秒后仍未取得文件。请确认游戏画面正在刷新后重试。");
        }
        finally
        {
            Volatile.Write(ref capturing, 0);
        }
    }

    // Stable v1.0.0 table in renderdoc_app.h. The module reference is held across async polling.
    private sealed unsafe class Runtime(nint module, nint table) : IDisposable
    {
        private readonly delegate* unmanaged[Cdecl]<uint> getNumCaptures =
            (delegate* unmanaged[Cdecl]<uint>)Marshal.ReadIntPtr(table, 13 * IntPtr.Size);
        private readonly delegate* unmanaged[Cdecl]<uint, byte*, uint*, ulong*, uint> getCapture =
            (delegate* unmanaged[Cdecl]<uint, byte*, uint*, ulong*, uint>)Marshal.ReadIntPtr(table, 14 * IntPtr.Size);
        private readonly delegate* unmanaged[Cdecl]<void> triggerCapture =
            (delegate* unmanaged[Cdecl]<void>)Marshal.ReadIntPtr(table, 15 * IntPtr.Size);
        private readonly delegate* unmanaged[Cdecl]<uint> isFrameCapturing =
            (delegate* unmanaged[Cdecl]<uint>)Marshal.ReadIntPtr(table, 20 * IntPtr.Size);

        internal static Runtime? TryOpen()
        {
            lock (ApiGate)
            {
                // With flags 0 this takes a reference only when renderdoc.dll is already loaded.
                if (!OperatingSystem.IsWindows() || !GetModuleHandleExW(0, "renderdoc.dll", out nint module))
                    return null;
                try
                {
                    if (!NativeLibrary.TryGetExport(module, "RENDERDOC_GetAPI", out nint address)) return null;
                    var getApi = (delegate* unmanaged[Cdecl]<int, nint*, int>)address;
                    nint table = 0;
                    if (getApi(10000, &table) != 1 || table == 0) return null;
                    var api = new Runtime(module, table);
                    if (api.getNumCaptures == null || api.getCapture == null ||
                        api.triggerCapture == null || api.isFrameCapturing == null) return null;
                    module = 0; // Ownership transferred to the Runtime.
                    return api;
                }
                finally
                {
                    if (module != 0) FreeLibrary(module);
                }
            }
        }

        internal uint Count() => getNumCaptures();
        internal uint IsCapturing() => isFrameCapturing();
        internal void Trigger() => triggerCapture();

        internal string ReadPath(uint index)
        {
            uint length = 0;
            if (getCapture(index, null, &length, null) == 0 || length == 0 || length > 131072)
                throw new InvalidOperationException("RenderDoc 未返回新帧的文件名。");
            // Leave room for the terminator even with versions reporting a length without it.
            byte[] buffer = new byte[length + 1];
            uint capacity = (uint)buffer.Length;
            fixed (byte* filename = buffer)
            {
                if (getCapture(index, filename, &capacity, null) == 0 || capacity > buffer.Length)
                    throw new InvalidOperationException("无法取得 RenderDoc 的抓帧路径。");
            }
            int end = Array.IndexOf(buffer, (byte)0);
            if (end <= 0) throw new InvalidOperationException("RenderDoc 返回了无效的抓帧路径。");
            string path = Encoding.UTF8.GetString(buffer, 0, end);
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".rdc", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("RenderDoc 返回的路径不是有效的 RDC 文件。");
            return path;
        }

        public void Dispose() => FreeLibrary(module);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetModuleHandleExW(uint flags, string name, out nint module);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FreeLibrary(nint module);
}
