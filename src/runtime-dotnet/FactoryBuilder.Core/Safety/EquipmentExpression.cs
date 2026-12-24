using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace FactoryBuilder.Core.Safety;

/// <summary>조건식 문법 트리. 문자열을 그때그때 자르지 않고 한 번만 해석해 재사용한다.</summary>
public abstract record ExprNode
{
    /// <summary>연산자 우선순위 (괄호가 필요한지 판단할 때 쓴다). 클수록 먼저 묶인다.</summary>
    internal abstract int Precedence { get; }
}

public sealed record NumberExpr(double Value, string Text) : ExprNode
{
    internal override int Precedence => 9;
    public override string ToString() => Text;
}

public sealed record SymbolExpr(string Name) : ExprNode
{
    internal override int Precedence => 9;
    public override string ToString() => Name;
}

public sealed record InPosExpr(string AxisId, string PositionId) : ExprNode
{
    internal override int Precedence => 9;
    public override string ToString() => $"{AxisId}.InPos({PositionId})";
}

public sealed record NotExpr(ExprNode Operand) : ExprNode
{
    internal override int Precedence => 8;
    public override string ToString() => Operand.Precedence >= 8 ? $"!{Operand}" : $"!({Operand})";
}

public sealed record NegateExpr(ExprNode Operand) : ExprNode
{
    internal override int Precedence => 8;
    public override string ToString() => Operand.Precedence >= 9 ? $"-{Operand}" : $"-({Operand})";
}

public sealed record BinaryExpr(string Op, ExprNode Left, ExprNode Right) : ExprNode
{
    internal override int Precedence => Op switch
    {
        "||" => 1,
        "&&" => 2,
        "+" or "-" => 5,
        "*" or "/" => 6,
        _ => 4 // 비교
    };

    public bool IsComparison => Precedence == 4;

    public override string ToString()
    {
        var l = Left.Precedence < Precedence || (IsComparison && Left.Precedence == 4) ? $"({Left})" : Left.ToString();
        // 오른쪽이 같은 우선순위면 (a - (b - c)) 처럼 괄호가 있어야 뜻이 유지된다. &&·||는 결합 순서와 상관없다.
        var needRight = Right.Precedence < Precedence || (Right.Precedence == Precedence && Op is not ("&&" or "||"));
        return $"{l} {Op} {(needRight ? $"({Right})" : Right.ToString())}";
    }
}

public sealed record ExpressionParseResult(ExprNode? Root, string? Error, int ErrorPosition)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// 인터락·전이 조건식 해석기.
/// 우선순위: ! → * / → + - → 비교(== != &lt; &lt;= &gt; &gt;=) → &amp;&amp; → ||. 괄호를 쓸 수 있고, AND/OR/NOT 으로 써도 된다.
/// </summary>
public static class EquipmentExpression
{
    private const int CacheLimit = 4096;
    private const int MaxDepth = 64;
    private static readonly ConcurrentDictionary<string, ExpressionParseResult> Cache = new(StringComparer.Ordinal);

    public static ExpressionParseResult Parse(string? expression)
    {
        var text = expression ?? "";
        if (Cache.TryGetValue(text, out var hit)) return hit;
        var result = ParseCore(text);
        if (Cache.Count >= CacheLimit) Cache.Clear();
        Cache[text] = result;
        return result;
    }

    private static ExpressionParseResult ParseCore(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(null, null, 0);
        try
        {
            var parser = new Parser(Tokenize(text));
            return new(parser.ParseAll(), null, 0);
        }
        catch (ExpressionSyntaxException ex)
        {
            return new(null, ex.Message, ex.Position);
        }
    }

    /// <summary>트리에 나오는 모든 이름을 순서대로 돌려준다 (검증·이름 변경용).</summary>
    public static IEnumerable<ExprNode> Leaves(ExprNode? node)
    {
        switch (node)
        {
            case null: yield break;
            case NotExpr n:
                foreach (var x in Leaves(n.Operand)) yield return x;
                break;
            case NegateExpr n:
                foreach (var x in Leaves(n.Operand)) yield return x;
                break;
            case BinaryExpr b:
                foreach (var x in Leaves(b.Left)) yield return x;
                foreach (var x in Leaves(b.Right)) yield return x;
                break;
            default:
                yield return node;
                break;
        }
    }

    /// <summary>
    /// 래더 표시용: 조건식을 "병렬 가지들의 직렬 접점"(OR of ANDs)으로 푼다.
    /// 가지가 너무 많아지면 null을 돌려준다(그때는 식 전체를 접점 하나로 보여 준다).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<ExprNode>>? ToBranches(ExprNode node, int maxBranches = 24)
    {
        var branches = Expand(node, negate: false, maxBranches);
        return branches;
    }

    private static List<IReadOnlyList<ExprNode>>? Expand(ExprNode node, bool negate, int max)
    {
        switch (node)
        {
            case NotExpr n:
                return Expand(n.Operand, !negate, max);
            case BinaryExpr { Op: "&&" or "||" } b:
            {
                var l = Expand(b.Left, negate, max);
                var r = Expand(b.Right, negate, max);
                if (l is null || r is null) return null;
                // 드모르간: 부정이면 AND와 OR가 바뀐다
                var isOr = (b.Op == "||") != negate;
                if (isOr)
                {
                    l.AddRange(r);
                    return l.Count <= max ? l : null;
                }
                if (l.Count * r.Count > max) return null;
                var product = new List<IReadOnlyList<ExprNode>>(l.Count * r.Count);
                foreach (var a in l)
                foreach (var c in r)
                    product.Add([.. a, .. c]);
                return product;
            }
            case BinaryExpr { IsComparison: true } cmp when negate:
                return [[cmp with { Op = InvertComparison(cmp.Op) }]];
            default:
                return [[negate ? new NotExpr(node) : node]];
        }
    }

    private static string InvertComparison(string op) => op switch
    {
        "==" => "!=",
        "!=" => "==",
        "<" => ">=",
        "<=" => ">",
        ">" => "<=",
        ">=" => "<",
        _ => op
    };

    private enum TokenKind { Number, Name, InPos, Op, LParen, RParen, End }

    private readonly record struct Token(TokenKind Kind, string Text, int Position, string Extra = "");

    private sealed class ExpressionSyntaxException(string message, int position) : Exception(message)
    {
        public int Position { get; } = position;
    }

    private static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '(') { tokens.Add(new(TokenKind.LParen, "(", i++)); continue; }
            if (c == ')') { tokens.Add(new(TokenKind.RParen, ")", i++)); continue; }

            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two is "&&" or "||" or "==" or "!=" or "<=" or ">=")
            {
                tokens.Add(new(TokenKind.Op, two, i));
                i += 2;
                continue;
            }
            if (c is '&' or '|') throw new ExpressionSyntaxException($"'{c}' 하나만 썼습니다. '{c}{c}'로 쓰세요.", i);
            if (c == '=') throw new ExpressionSyntaxException("'='는 쓸 수 없습니다. 같은지 비교하려면 '=='로 쓰세요.", i);
            if (c is '!' or '<' or '>' or '+' or '-' or '*' or '/')
            {
                tokens.Add(new(TokenKind.Op, c.ToString(), i++));
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1])))
            {
                var start = i;
                while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
                if (i < s.Length && s[i] is 'e' or 'E')
                {
                    var save = i++;
                    if (i < s.Length && s[i] is '+' or '-') i++;
                    if (i < s.Length && char.IsAsciiDigit(s[i])) while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                    else i = save;
                }
                var raw = s[start..i];
                if (i < s.Length && (char.IsLetter(s[i]) || s[i] == '_'))
                    throw new ExpressionSyntaxException($"이름은 숫자로 시작할 수 없습니다: '{raw}{s[i]}…'", start);
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw new ExpressionSyntaxException($"숫자 '{raw}'를 읽을 수 없습니다.", start);
                tokens.Add(new(TokenKind.Number, raw, start));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '.')) i++;
                var name = s[start..i];
                if (name.EndsWith(".InPos", StringComparison.OrdinalIgnoreCase))
                {
                    var j = i;
                    while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                    if (j < s.Length && s[j] == '(')
                    {
                        var close = s.IndexOf(')', j);
                        if (close < 0) throw new ExpressionSyntaxException($"'{name}(' 뒤에 닫는 괄호가 없습니다.", j);
                        var pos = s[(j + 1)..close].Trim();
                        if (pos.Length == 0) throw new ExpressionSyntaxException($"'{name}( )' 안에 포지션 이름을 적으세요.", j);
                        tokens.Add(new(TokenKind.InPos, name[..^6], start, pos));
                        i = close + 1;
                        continue;
                    }
                }
                if (name.EndsWith('.')) throw new ExpressionSyntaxException($"'{name}' 뒤에 항목 이름이 없습니다.", start);
                tokens.Add(name.ToUpperInvariant() switch
                {
                    "AND" => new(TokenKind.Op, "&&", start),
                    "OR" => new(TokenKind.Op, "||", start),
                    "NOT" => new(TokenKind.Op, "!", start),
                    _ => new(TokenKind.Name, name, start)
                });
                continue;
            }
            throw new ExpressionSyntaxException($"'{c}'는 조건식에 쓸 수 없는 글자입니다.", i);
        }
        tokens.Add(new(TokenKind.End, "", s.Length));
        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _i;
        private int _depth;
        private Token Cur => tokens[_i];

        public ExprNode ParseAll()
        {
            var node = ParseOr();
            if (Cur.Kind == TokenKind.RParen) throw new ExpressionSyntaxException("짝이 맞지 않는 ')'가 있습니다.", Cur.Position);
            if (Cur.Kind != TokenKind.End) throw new ExpressionSyntaxException($"'{Describe(Cur)}' 앞에 && 또는 || 가 빠졌습니다.", Cur.Position);
            return node;
        }

        private bool TryOp(out string op, params ReadOnlySpan<string> ops)
        {
            op = "";
            if (Cur.Kind != TokenKind.Op) return false;
            foreach (var o in ops)
            {
                if (Cur.Text != o) continue;
                op = o;
                _i++;
                return true;
            }
            return false;
        }

        private ExprNode ParseOr()
        {
            if (++_depth > MaxDepth) throw new ExpressionSyntaxException("괄호가 너무 깊습니다.", Cur.Position);
            var node = ParseAnd();
            while (TryOp(out _, "||")) node = new BinaryExpr("||", node, ParseAnd());
            _depth--;
            return node;
        }

        private ExprNode ParseAnd()
        {
            var node = ParseComparison();
            while (TryOp(out _, "&&")) node = new BinaryExpr("&&", node, ParseComparison());
            return node;
        }

        private ExprNode ParseComparison()
        {
            // '!'는 비교 전체를 뒤집는다: !A == 0 은 !(A == 0). 기존 조건식의 해석을 그대로 유지한다.
            if (TryOp(out _, "!"))
            {
                if (++_depth > MaxDepth) throw new ExpressionSyntaxException("'!'가 너무 많습니다.", Cur.Position);
                var operand = ParseComparison();
                _depth--;
                return new NotExpr(operand);
            }
            var left = ParseSum();
            if (!TryOp(out var op, "<=", ">=", "==", "!=", "<", ">")) return left;
            var right = ParseSum();
            if (Cur.Kind == TokenKind.Op && Cur.Text is "<=" or ">=" or "==" or "!=" or "<" or ">")
                throw new ExpressionSyntaxException("비교를 연달아 쓸 수 없습니다. 예: A > 1 && A < 5", Cur.Position);
            return new BinaryExpr(op, left, right);
        }

        private ExprNode ParseSum()
        {
            var node = ParseProduct();
            while (TryOp(out var op, "+", "-")) node = new BinaryExpr(op, node, ParseProduct());
            return node;
        }

        private ExprNode ParseProduct()
        {
            var node = ParseFactor();
            while (TryOp(out var op, "*", "/")) node = new BinaryExpr(op, node, ParseFactor());
            return node;
        }

        private ExprNode ParseFactor()
        {
            var t = Cur;
            switch (t.Kind)
            {
                case TokenKind.Number:
                    _i++;
                    return new NumberExpr(double.Parse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture), t.Text);
                case TokenKind.Name:
                    _i++;
                    return new SymbolExpr(t.Text);
                case TokenKind.InPos:
                    _i++;
                    return new InPosExpr(t.Text, t.Extra);
                case TokenKind.LParen:
                {
                    _i++;
                    var inner = ParseOr();
                    if (Cur.Kind != TokenKind.RParen) throw new ExpressionSyntaxException("닫는 괄호 ')'가 없습니다.", t.Position);
                    _i++;
                    return inner;
                }
                case TokenKind.Op when t.Text == "-":
                {
                    _i++;
                    if (++_depth > MaxDepth) throw new ExpressionSyntaxException("'-'가 너무 많습니다.", t.Position);
                    var operand = ParseFactor();
                    _depth--;
                    return operand is NumberExpr n ? new NumberExpr(-n.Value, "-" + n.Text) : new NegateExpr(operand);
                }
                case TokenKind.End:
                    throw new ExpressionSyntaxException("식이 끝까지 적히지 않았습니다.", t.Position);
                default:
                    throw new ExpressionSyntaxException($"'{Describe(t)}' 자리에 신호·축 이름이나 숫자가 와야 합니다.", t.Position);
            }
        }

        private static string Describe(Token t) => t.Kind == TokenKind.InPos ? $"{t.Text}.InPos({t.Extra})" : t.Text;
    }
}
