namespace FactoryBuilder.Core.Safety;

/// <summary>스텝 동작의 인자 표기법. 실행부와 검증기가 같은 해석을 쓰도록 한곳에 둔다.</summary>
public static class StepArgument
{
    /// <summary>"위치 @ 속도" 를 나눈다. 속도는 생략할 수 있다. 예: "120.5 @ 300", "Recipe.PickX + 2 @ Recipe.PickSpeed"</summary>
    public static (string Position, string? Velocity) SplitMove(string? argument)
    {
        var text = argument ?? "";
        var at = text.IndexOf('@');
        if (at < 0) return (text.Trim(), null);
        var vel = text[(at + 1)..].Trim();
        return (text[..at].Trim(), vel.Length == 0 ? null : vel);
    }

    /// <summary>켜기/끄기 값. 알아볼 수 없으면 null.</summary>
    public static bool? ParseOnOff(string? argument) => (argument ?? "").Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" => true,
        "off" or "false" or "0" => false,
        _ => null
    };
}
