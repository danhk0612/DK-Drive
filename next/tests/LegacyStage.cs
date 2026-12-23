using System.Diagnostics;

namespace DKDrive;

internal static class LegacyStage
{
    // Experimental only. The VFS may finish writing locally while SFTP still
    // has a different version. Never treat an empty VFS queue as publication.
    internal static async Task<ProcessStartInfo> PrepareLocalStage(this MountPlan plan, Profile p, string input)
    {
        if (p.Protocol != "SFTP" || p.ReadOnly || p.Folder.Contains('"'))
            throw new IOException("격리된 SFTP 쓰기 시험 설정을 확인하세요.");
        var cmd = await plan.Prepare(p, input, false);
        var local = Path.Combine(plan.CachePath(p), "stage");
        Directory.CreateDirectory(local);
        var source = cmd.ArgumentList[1].Replace('\\', '/');
        // A new staging session must not serve stale VFS bytes from a verified edit.
        var overlay = "stage" + Guid.NewGuid().ToString("N");
        var prefix = "RCLONE_CONFIG_" + overlay.ToUpperInvariant() + "_";
        cmd.Environment[prefix + "TYPE"] = "union";
        cmd.Environment[prefix + "UPSTREAMS"] = $"\"{local.Replace('\\', '/')}\" \"{source}:ro\"";
        cmd.Environment[prefix + "ACTION_POLICY"] = "all";
        cmd.Environment[prefix + "CREATE_POLICY"] = "all";
        cmd.Environment[prefix + "SEARCH_POLICY"] = "ff";
        cmd.ArgumentList[1] = overlay + ":";
        return cmd;
    }
}
