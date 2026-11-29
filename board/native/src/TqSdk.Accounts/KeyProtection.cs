using System.Runtime.InteropServices;

namespace TqSdk.Accounts;

/// <summary>
/// 账户主密钥的 OS 保护。Windows 使用 DPAPI（当前用户范围）；其它 Unix 平台
/// 使用 0600 随机密钥文件。文件带 "DPAPI1" 前缀后可无歧义迁移/识别。
/// </summary>
internal static class KeyProtection
{
    private static readonly byte[] DpapiPrefix = "DPAPI1"u8.ToArray();

    public static byte[] Protect(byte[] key)
    {
        if (!OperatingSystem.IsWindows()) return key;
        var protectedBytes = WindowsDpapi.Protect(key);
        var result = new byte[DpapiPrefix.Length + protectedBytes.Length];
        DpapiPrefix.CopyTo(result, 0);
        protectedBytes.CopyTo(result, DpapiPrefix.Length);
        return result;
    }

    public static byte[] Unprotect(byte[] stored)
    {
        if (!stored.AsSpan().StartsWith(DpapiPrefix)) return stored;
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI 账户密钥只能在 Windows 上读取");
        }
        return WindowsDpapi.Unprotect(stored[DpapiPrefix.Length..]);
    }

    private static class WindowsDpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob input,
            string? description,
            IntPtr entropy,
            IntPtr reserved,
            IntPtr prompt,
            int flags,
            out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob input,
            IntPtr description,
            IntPtr entropy,
            IntPtr reserved,
            IntPtr prompt,
            int flags,
            out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public static byte[] Protect(byte[] value) =>
            Transform(value, protect: true);

        public static byte[] Unprotect(byte[] value) =>
            Transform(value, protect: false);

        private static byte[] Transform(byte[] value, bool protect)
        {
            var input = new DataBlob { Size = value.Length, Data = Marshal.AllocHGlobal(value.Length) };
            try
            {
                Marshal.Copy(value, 0, input.Data, value.Length);
                var ok = protect
                    ? CryptProtectData(ref input, "tqsdk-account-key", IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, 0, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, 0, out output);
                if (!ok)
                {
                    throw new InvalidOperationException(
                        "DPAPI failed: " + Marshal.GetLastWin32Error());
                }
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
    }
}
