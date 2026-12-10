using System.Net;

namespace CWGaming.Shared;

/// <summary>
/// Login hardening settings, read from the environment. Defaults keep the stock behaviour except the two protections,
/// which are on:
///   CWGAMING_LOGIN_TIMEOUT=60          seconds a connection may sit before signing in             (0 = off)
///   CWGAMING_IP_FAIL_MAX=12            failed logins from one IP ...                              (0 = off)
///   CWGAMING_IP_FAIL_WINDOW=300        ... within this many seconds cool that IP off
///   CWGAMING_MAX_LOGIN_TRIES=3         failed logins on one connection before it is closed
///   CWGAMING_MAX_ACCOUNTS_PER_IP=0     accounts that may be created from one IP                   (0 = unlimited)
///   CWGAMING_REGISTRATION=1            0 = "new" is refused (login only)
///   CWGAMING_WELCOME_ART=path          the login art file, CP437 ANSI                            (unset = the stock art)
/// </summary>
public static class LoginSettings
{
    public static int LoginTimeoutSeconds => Int("CWGAMING_LOGIN_TIMEOUT", 60, 0);
    public static int IpFailMax => Int("CWGAMING_IP_FAIL_MAX", 12, 0);
    public static int IpFailWindowSeconds => Int("CWGAMING_IP_FAIL_WINDOW", 300, 1);
    public static int MaxLoginTries => Int("CWGAMING_MAX_LOGIN_TRIES", 3, 1);
    public static int MaxAccountsPerIp => Int("CWGAMING_MAX_ACCOUNTS_PER_IP", 0, 0);
    public static bool RegistrationOpen => Int("CWGAMING_REGISTRATION", 1, 0) != 0;
    public static string? WelcomeArtPath => Environment.GetEnvironmentVariable("CWGAMING_WELCOME_ART") is { Length: > 0 } p ? p : null;

    private static int Int(string name, int fallback, int min)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? Math.Max(min, v) : fallback;

    public static string Describe()
        => $"login timeout {LoginTimeoutSeconds}s, failed-login cool-off {IpFailMax} per {IpFailWindowSeconds}s, " +
           $"{MaxLoginTries} tries per connection, {MaxAccountsPerIp} accounts per IP, registration {(RegistrationOpen ? "open" : "closed")}, " +
           $"welcome art {(WelcomeArtPath == null ? "(stock)" : File.Exists(WelcomeArtPath) ? WelcomeArtPath : WelcomeArtPath + " (missing, so the stock art)")}";
}

/// <summary>
/// The per-IP failed-login cool-off, in memory. The window starts at an IP's first failure;
/// once that IP has <c>max</c> failures inside it, new connections from it are refused until the window (counted
/// from the first failure) runs out, then the count starts again. Blunts password guessing and the PBKDF2 CPU cost
/// of it. Thread-safe.
/// </summary>
public sealed class FailedLoginCooloff
{
    private sealed class Entry { public int Fails; public DateTime First; }

    private readonly Dictionary<string, Entry> _byIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Func<DateTime> _utcNow;
    private readonly Func<int> _max, _windowSeconds;

    public FailedLoginCooloff(Func<int>? max = null, Func<int>? windowSeconds = null, Func<DateTime>? utcNow = null)
    {
        _max = max ?? (() => LoginSettings.IpFailMax);
        _windowSeconds = windowSeconds ?? (() => LoginSettings.IpFailWindowSeconds);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public void NoteFailure(string? rawIp)
    {
        string? ip = Key(rawIp);
        if (ip == null || _max() <= 0) return;
        var now = _utcNow();
        lock (_gate)
        {
            if (!_byIp.TryGetValue(ip, out var e) || Expired(e, now))
                _byIp[ip] = e = new Entry { First = now };
            e.Fails++;
            if (_byIp.Count > 4096)   // drop finished windows so a scan of many addresses cannot grow this forever
                foreach (var k in _byIp.Where(kv => Expired(kv.Value, now)).Select(kv => kv.Key).ToList())
                    _byIp.Remove(k);
        }
    }

    public bool IsCoolingOff(string? rawIp)
    {
        string? ip = Key(rawIp);
        int max = _max();
        if (ip == null || max <= 0) return false;
        var now = _utcNow();
        lock (_gate)
        {
            if (!_byIp.TryGetValue(ip, out var e)) return false;
            if (Expired(e, now)) { _byIp.Remove(ip); return false; }
            return e.Fails >= max;
        }
    }

    private bool Expired(Entry e, DateTime now) => (now - e.First).TotalSeconds > _windowSeconds();

    private static string? Key(string? rawIp)
    {
        if (string.IsNullOrWhiteSpace(rawIp)) return null;
        string s = rawIp.Trim();
        if (IPAddress.TryParse(s, out var a) || (IPEndPoint.TryParse(s, out var ep) && (a = ep.Address) != null))
            return (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();
        return s;
    }
}
