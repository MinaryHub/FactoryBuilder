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
    DateTime IssuedAtUtc);

/// <summary>
/// Role-Based Access Control (RBAC) manager separating shop-floor Operators, Equipment Engineers, and Fab Admins.
/// </summary>
public sealed class UserRoleAuthManager
{
    private readonly ConcurrentDictionary<string, AuthSession> _sessions = new(StringComparer.Ordinal);
    private readonly string _engineerPin;
    private readonly string _adminPin;

    public UserRoleAuthManager()
    {
        var eng = Environment.GetEnvironmentVariable("FB_PIN_ENGINEER");
        var adm = Environment.GetEnvironmentVariable("FB_PIN_ADMIN");
        UsingDefaultEngineerPin = string.IsNullOrWhiteSpace(eng);
        UsingDefaultAdminPin = string.IsNullOrWhiteSpace(adm);
        _engineerPin = UsingDefaultEngineerPin ? "1234" : eng!.Trim();
        _adminPin = UsingDefaultAdminPin ? "9999" : adm!.Trim();
    }

    /// <summary>환경변수로 PIN을 정하지 않아 공개된 기본값(1234/9999)을 쓰는 중인지. 원격 로그인 차단에 쓴다.</summary>
    public bool UsingDefaultEngineerPin { get; }
    public bool UsingDefaultAdminPin { get; }

    public bool TryAuthenticate(string roleName, string? pin, out AuthSession? session, out string message)
    {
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

        var token = Guid.NewGuid().ToString("N");
        var displayName = targetRole switch
        {
            UserRole.Operator => "현장 오퍼레이터 (Operator)",
            UserRole.Engineer => "장비 엔지니어 (Engineer)",
            UserRole.Admin => "시스템 관리자 (Admin)",
            _ => targetRole.ToString()
        };

        session = new AuthSession(token, targetRole, displayName, DateTime.UtcNow);
        _sessions[token] = session;
        message = $"{displayName} 권한으로 전환되었습니다.";
        return true;
    }

    /// <summary>
    /// 같은 프로세스 안의 내장 모듈(예: 3D 레이아웃 빌더)용 세션을 PIN 없이 발급한다.
    /// HTTP로는 발급할 수 없고, 호스트 코드에서만 호출한다.
    /// </summary>
    public AuthSession CreateServiceSession(string displayName, UserRole role)
    {
        var session = new AuthSession(Guid.NewGuid().ToString("N"), role, displayName, DateTime.UtcNow);
        _sessions[session.Token] = session;
        return session;
    }

    public UserRole ResolveRole(string? tokenHeader, string? roleHintHeader, UserRole defaultIfUnspecified = UserRole.Engineer)
    {
        if (!string.IsNullOrWhiteSpace(tokenHeader) && _sessions.TryGetValue(tokenHeader.Trim(), out var session))
        {
            return session.Role;
        }

        if (!string.IsNullOrWhiteSpace(roleHintHeader) &&
            Enum.TryParse<UserRole>(roleHintHeader.Trim(), ignoreCase: true, out var hinted) &&
            hinted == UserRole.Operator)
        {
            return UserRole.Operator;
        }

        return defaultIfUnspecified;
    }

    public static bool IsPermitted(UserRole role, UserRole minimumRequired) =>
        (int)role >= (int)minimumRequired;
}
