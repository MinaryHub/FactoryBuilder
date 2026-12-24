using System.Globalization;
using System.Text.RegularExpressions;

namespace FactoryBuilder.Core.Models;

/// <summary>
/// 바이트 단위 메모리를 가진 PLC(지멘스 S7, LS XGT)의 주소. 비트면 Bit가 0~7, 워드·더블워드면 -1이다.
/// 검증기와 통신 드라이버가 같은 해석을 쓰도록 여기 한 곳에만 둔다.
/// </summary>
/// <param name="Area">S7: "DB10" / "M" / "I" / "Q". XGT: "P" / "M" / "K" / "L" / "F" / "D" / "R" / "W".</param>
public readonly record struct PlcAddress(string Area, int Byte, int Bit)
{
    public bool IsBit => Bit >= 0;

    /// <summary>PC가 써도 되는 영역인가 (S7 입력 I와 XGT 특수 릴레이 F는 읽기 전용).</summary>
    public bool IsWritable => Area is not ("I" or "F");

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // ---- Siemens S7 ------------------------------------------------------------------

    /// <summary>비트: "DB10.DBX0.3", "M10.3", "I0.0"(E), "Q0.0"(A).</summary>
    public static bool TryParseS7Bit(string? text, out PlcAddress address)
    {
        address = default;
        var s = Clean(text);
        var m = Regex.Match(s, @"^DB(\d{1,5})\.DBX(\d{1,5})\.([0-7])$", Options);
        if (m.Success) return Make($"DB{Int(m, 1)}", Int(m, 2), Int(m, 3), out address);
        m = Regex.Match(s, @"^([MIEQA])(\d{1,5})\.([0-7])$", Options);
        return m.Success && Make(S7Area(m.Groups[1].Value), Int(m, 2), Int(m, 3), out address);
    }

    /// <summary>16비트: "DB10.DBW4", "MW20", "IW64", "QW80".</summary>
    public static bool TryParseS7Word(string? text, out PlcAddress address) => TryParseS7Sized(text, "W", out address);

    /// <summary>32비트 DINT: "DB10.DBD8", "MD20".</summary>
    public static bool TryParseS7DoubleWord(string? text, out PlcAddress address) => TryParseS7Sized(text, "D", out address);

    private static bool TryParseS7Sized(string? text, string size, out PlcAddress address)
    {
        address = default;
        var s = Clean(text);
        var m = Regex.Match(s, $@"^DB(\d{{1,5}})\.DB{size}(\d{{1,5}})$", Options);
        if (m.Success) return Make($"DB{Int(m, 1)}", Int(m, 2), -1, out address);
        m = Regex.Match(s, $@"^([MIEQA]){size}(\d{{1,5}})$", Options);
        return m.Success && Make(S7Area(m.Groups[1].Value), Int(m, 2), -1, out address);
    }

    private static string S7Area(string letter) => letter.ToUpperInvariant() switch
    {
        "E" => "I", // 독일어 표기 (Eingang / Ausgang)
        "A" => "Q",
        var x => x
    };

    // ---- LS ELECTRIC XGT --------------------------------------------------------------

    private const string XgtAreas = "[PMKLFDRW]";

    /// <summary>
    /// 비트: "M0010A"(워드 10, 비트 A — XGK/XGB 표기, P·M·K·L·F), "D100.A"(모든 영역), "%MX170"(XGI 표기, 10진 비트 번호).
    /// </summary>
    public static bool TryParseXgtBit(string? text, out PlcAddress address)
    {
        address = default;
        var s = Clean(text);
        var m = Regex.Match(s, $@"^%({XgtAreas})X(\d{{1,7}})$", Options);
        if (m.Success) return Make(Upper(m, 1), Int(m, 2) / 8, Int(m, 2) % 8, out address);
        m = Regex.Match(s, $@"^({XgtAreas})(\d{{1,6}})\.([0-9A-F])$", Options);
        if (!m.Success) m = Regex.Match(s, @"^([PMKLF])(\d{0,6})([0-9A-F])$", Options);
        if (!m.Success) return false;
        var word = m.Groups[2].Length == 0 ? 0 : Int(m, 2);
        var bit = int.Parse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Make(Upper(m, 1), word * 2 + bit / 8, bit % 8, out address);
    }

    /// <summary>16비트 워드: "D100", "M0010", "%DW100".</summary>
    public static bool TryParseXgtWord(string? text, out PlcAddress address)
    {
        address = default;
        var m = Regex.Match(Clean(text), $@"^(?:%({XgtAreas})W|({XgtAreas}))(\d{{1,6}})$", Options);
        return m.Success && Make((m.Groups[1].Value + m.Groups[2].Value).ToUpperInvariant(), Int(m, 3) * 2, -1, out address);
    }

    /// <summary>32비트(두 워드): 시작 워드 "D100" 또는 XGI 더블워드 번호 "%DD50"(= D100).</summary>
    public static bool TryParseXgtDoubleWord(string? text, out PlcAddress address)
    {
        var m = Regex.Match(Clean(text), $@"^%({XgtAreas})D(\d{{1,6}})$", Options);
        if (m.Success) return Make(Upper(m, 1), Int(m, 2) * 4, -1, out address);
        return TryParseXgtWord(text, out address);
    }

    // ---- 공통 ------------------------------------------------------------------------

    private static bool Make(string area, int byteOffset, int bit, out PlcAddress address)
    {
        address = new PlcAddress(area, byteOffset, bit);
        return byteOffset is >= 0 and <= 1_048_575; // S7 주소 필드(24비트, 비트 단위)가 표현할 수 있는 범위보다 작게
    }

    private static string Clean(string? text) => (text ?? "").Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
    private static string Upper(Match m, int group) => m.Groups[group].Value.ToUpperInvariant();
    private static int Int(Match m, int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    public override string ToString() => IsBit ? $"{Area}.{Byte}.{Bit}" : $"{Area}.{Byte}";
}
