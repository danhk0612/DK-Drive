namespace DKDrive;

record Performance(bool Network, string Cache, int SizeGB, int Hours, int WriteBack, int DirTime,
    int BufferMB, int Transfers, int Bandwidth, int Timeout, int SftpRequests = 0)
{
    public static Performance From(Profile p) => new(p.Network, p.Cache, p.SizeGB, p.Hours, p.WriteBack,
        p.DirTime, p.BufferMB, p.Transfers, p.Bandwidth, p.Timeout, p.Protocol == "SFTP" ? p.SftpRequests : 0);

    // The WinFsp views refresh content independently of their listing lifetime.
    // A direct rclone read must not inherit its non-zero listing lifetime.
    public static Performance Recommended(string protocol, string usage, bool overlay)
    {
        var preset = For(protocol, usage);
        if (protocol != "SFTP" || preset.DirTime != 0) return preset;
        if (!overlay) return usage == "일반 NAS" ? preset with { DirTime = 5 } : preset;
        return preset with { DirTime = 5, SftpRequests = usage == "일반 NAS" ? 4 : preset.SftpRequests };
    }

    internal static bool StreamReadOnly(Profile p, bool recoveryHold)
    {
        if (recoveryHold || !p.LocalReadOnly || p.Protocol != "SFTP" || p.Usage != "일반 NAS" ||
            p.Folder.IndexOfAny(['[', ']']) >= 0 || p.Cache != "writes") return false;
        var preset = For(p.Protocol, p.Usage);
        return preset.DirTime == 0 && (p.DirTime == 5 ||
            (p.PresetVersion == 1 && From(p) == preset));
    }

    public static Profile UpgradeOverlayPreset(Profile p)
    {
        // Only migrate an exact 1.0 preset. In particular a user who explicitly
        // chooses zero in 1.1 must be able to keep doing so after a restart.
        if (p.LocalReadOnly || p.PresetVersion != 1 ||
            p.Usage is not ("일반 NAS" or "외부망" or "개발 작업") || From(p) != For(p.Protocol, p.Usage))
            return p;
        var next = Recommended(p.Protocol, p.Usage, true);
        return p with { DirTime = next.DirTime, SftpRequests = next.SftpRequests, PresetVersion = 2 };
    }

    public static Performance For(string protocol, string usage)
    {
        bool dav = protocol == "WebDAV";
        // A full cache can combine old and new ranges of the same file.
        // With writes caching, a stale listing can truncate a reopened growing file.
        // The PC overlay checks the downloaded length and uses this interval for polling.
#if DK_DEVELOPMENT
        bool pc = !dav;
#else
        const bool pc = false;
#endif
        // Keep the PC overlay and WebDAV tuning separate from the SFTP mount.
        bool nasRead = !dav && !pc;
        return usage switch
        {
            "개발 작업" => new(true, "writes", 10, 1, 1, pc ? 15 : 0, 16, 4, 0, 30, dav ? 0 : 2),
            "외부망" => new(true, pc ? "full" : "writes", 10, 4, 5, pc ? 120 : 0, 16, 2, 0, 60),
            "일반 NAS" => new(true, pc ? "full" : "writes", 10, 1, 2, pc ? 60 : 0, nasRead ? 4 : 32, 4, 0, 30, dav ? 0 : nasRead ? 1 : 4),
            _ => throw new ArgumentOutOfRangeException(nameof(usage))
        };
    }

    internal const int Maximum = 999999;

    internal Performance Repair(Performance fallback)
    {
        static int Valid(int value, int other, int min = 0) => value >= min && value <= Maximum ? value : other;
        return this with
        {
            Cache = Cache is "full" or "writes" ? Cache : fallback.Cache,
            SizeGB = Valid(SizeGB, fallback.SizeGB, 1),
            Hours = Valid(Hours, fallback.Hours, 1),
            WriteBack = Valid(WriteBack, fallback.WriteBack),
            DirTime = Valid(DirTime, fallback.DirTime),
            BufferMB = Valid(BufferMB, fallback.BufferMB),
            Transfers = Valid(Transfers, fallback.Transfers),
            Bandwidth = Valid(Bandwidth, fallback.Bandwidth),
            Timeout = Valid(Timeout, fallback.Timeout),
            SftpRequests = Valid(SftpRequests, fallback.SftpRequests)
        };
    }

    public static string CacheName(string mode) => mode switch
    {
        "full" => "전체 캐시", "writes" => "쓰기 캐시", _ => "지원되지 않는 값"
    };
    internal string[] Display() => [Network?"네트워크":"로컬",CacheName(Cache),SizeGB+" GiB",Hours+"시간",WriteBack+"초",
        DirTime+"초",BufferMB+" MiB",Transfers==0?"기본값":Transfers+"개",
        Bandwidth==0?"무제한":Bandwidth+" MiB/s",Timeout==0?"기본값":Timeout+"초",
        SftpRequests==0?"기본값":SftpRequests+"개"];

    public string Changes(Performance next)
    {
        string[] names = ["드라이브 형식", "파일 캐시", "캐시 용량", "보존 시간", "서버 반영 대기", "폴더 정보 유지", "버퍼", "동시 전송", "속도 제한", "연결 제한", "파일당 동시 요청"];
        var a = Display();
        var b = next.Display();
        return string.Join(Environment.NewLine, Enumerable.Range(0, a.Length).Where(i => a[i] != b[i])
            .Select(i => $"{names[i]}    {a[i]} → {b[i]}"));
    }
}
