using System.Runtime.Loader;
using System.Security.Cryptography;

namespace DKDrive;

internal static class BetaRuntime
{
    // rclone-v1.76.1-windows-amd64.zip, verified against the upstream SHA256SUMS.
    internal const string ExpectedHash = "A85E45EA173C71FBA29698C784A2AF6173A3BAAFC522E67B409C3DE6C4AD80C7";
    const string Missing = @"%LOCALAPPDATA%\DK-Drive\Next 폴더에 공식 rclone 1.76.1 Windows amd64의 rclone.exe를 준비하고 다시 실행하세요.";
    static FileStream? verified;
    static bool started;

    internal static bool Ready()
    {
        string bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinFsp", "bin");
        try
        {
            if (!File.Exists(Path.Combine(bin, "winfsp-x64.dll"))) throw new FileNotFoundException();
            AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(bin, "winfsp-msil.dll"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            MessageBox.Show("WinFsp 설치를 확인하세요. Windows x64용 WinFsp를 설치한 뒤 다시 실행하세요.",
                "DK-Drive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        started = true;
        try { verified = OpenVerified(MountPlan.Default.Exe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Keep access to local recovery even if the external tool is missing.
            MessageBox.Show("rclone 파일이 없거나 검증에 실패했습니다.\n" + Missing +
                "\n드라이브 연결 없이 PC 저장본을 확인할 수 있습니다.", "DK-Drive",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return true;
    }

    internal static FileStream OpenVerified(string path)
    {
        // Keep the executable locked against replacement for this process lifetime.
        var file = File.OpenRead(path);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(file)) != ExpectedHash) throw new IOException(Missing);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static void CheckCommand(string path)
    {
        if (started && !string.Equals(verified?.Name, path, StringComparison.OrdinalIgnoreCase))
            throw new IOException(Missing);
    }
}
