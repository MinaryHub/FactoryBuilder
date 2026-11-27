using System.Collections.Concurrent;

namespace FactoryBuilder.Core.Management;

public enum UserRole
{
    Operator = 1,
    Engineer = 2,
    Admin = 3
}

public sealed record AuthSession(
    string Token,
    UserRole Role,
    string DisplayName,
    DateTime IssuedAtUtc,
    DateTime? ExpiresAtUtc = null);

/// <summary>
/// Role-Based Access Control (RBAC) manager separating shop-floor Operators, Equipment Engineers, and Fab Admins.
/// </summary>
public sealed class UserRoleAuthManager
{
    private readonly ConcurrentDictionary<string, AuthSession> _sessions = new(StringComparer.Ordinal);
    private readonly string _engineerPin;
    private readonly string _adminPin;

    /// <summary>세션 토큰 유효 시간 (기본 8시간, FB_SESSION_TTL_MINUTES 환경변수로 조정 가능).</summary>
    public TimeSpan SessionTtl { get; set; }

    public UserRoleAuthManager()
    {
        var eng = Environment.GetEnvironmentVariable("FB_PIN_ENGINEER");
        var adm = Environment.GetEnvironmentVariable("FB_PIN_ADMIN");
        UsingDefaultEngineerPin = string.IsNullOrWhiteSpace(eng);
        UsingDefaultAdminPin = string.IsNullOrWhiteSpace(adm);
        _engineerPin = UsingDefaultEngineerPin ? "1234" : eng!.Trim();
        _adminPin = UsingDefaultAdminPin ? "9999" : adm!.Trim();

        var ttlRaw = Environment.GetEnvironmentVariable("FB_SESSION_TTL_MINUTES");
        var ttlMin = int.TryParse(ttlRaw, out var parsed) ? Math.Clamp(parsed, 1, 1440 * 7) : 480;
        SessionTtl = TimeSpan.FromMinutes(ttlMin);
    }

    /// <summary>환경변수로 PIN을 정하지 않아 공개된 기본값(1234/9999)을 쓰는 중인지. 원격 로그인 차단에 쓴다.</summary>
    public bool UsingDefaultEngineerPin { get; }
    public bool UsingDefaultAdminPin { get; }

    public bool TryAuthenticate(string roleName, string? pin, out AuthSession? session, out string message)
    {
        PruneExpiredSessions();
        session = null;
        if (!Enum.TryParse<UserRole>(roleName, ignoreCase: true, out var targetRole))
        {
            message = $"알 수 없는 권한 등급입니다: {roleName}";
            return false;
        }

        var cleanPin = (pin ?? "").Trim();
        switch (targetRole)
        {
            case UserRole.Operator:
                break;

            case UserRole.Engineer:
                if (!string.Equals(cleanPin, _engineerPin, StringComparison.Ordinal) &&
                    !string.Equals(cleanPin, _adminPin, StringComparison.Ordinal))
                {
                    message = "엔지니어 보안 PIN 번호가 일치하지 않습니다.";
                    return false;
                }
                break;

            case UserRole.Admin:
                if (!string.Equals(cleanPin, _adminPin, StringComparison.Ordinal))
                {
                    message = "관리자(Admin) 보안 PIN 번호가 일치하지 않습니다.";
                    return false;
                }
                break;
        }

        var now = DateTime.UtcNow;
        var token = Guid.NewGuid().ToString("N");
        var displayName = targetRole switch
        {
            UserRole.Operator => "현장 오퍼레이터 (Operator)",
            UserRole.Engineer => "장비 엔지니어 (Engineer)",
            UserRole.Admin => "시스템 관리자 (Admin)",
            _ => targetRole.ToString()
        };

        session = new AuthSession(token, targetRole, displayName, now, now + SessionTtl);
        _sessions[token] = session;
        message = $"{displayName} 권한으로 전환되었습니다.";
        return true;
    }

    /// <summary>로그아웃·잠금 시 토큰을 즉시 폐기한다.</summary>
    public bool RevokeToken(string? tokenHeader)
    {
        if (string.IsNullOrWhiteSpace(tokenHeader)) return false;
        return _sessions.TryRemove(tokenHeader.Trim(), out _);
    }

    public UserRole ResolveRole(string? tokenHeader, string? roleHintHeader, UserRole defaultIfUnspecified = UserRole.Engineer)
    {
        if (!string.IsNullOrWhiteSpace(tokenHeader))
        {
            var key = tokenHeader.Trim();
            if (_sessions.TryGetValue(key, out var session))
            {
                if (session.ExpiresAtUtc is { } exp && DateTime.UtcNow > exp)
                {
                    _sessions.TryRemove(key, out _);
                }
                else
                {
                    return session.Role;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(roleHintHeader) &&
            Enum.TryParse<UserRole>(roleHintHeader.Trim(), ignoreCase: true, out var hinted) &&
            hinted == UserRole.Operator)
        {
            return UserRole.Operator;
        }

        return defaultIfUnspecified;
    }

    private void PruneExpiredSessions()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAtUtc is { } exp && now > exp)
            {
                _sessions.TryRemove(kv.Key, out _);
            }
        }
    }

    public static bool IsPermitted(UserRole role, UserRole minimumRequired) =>
        (int)role >= (int)minimumRequired;
}
