using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Scheduler.Shared.Calendars;
using Scheduler.Shared.Models;

namespace Scheduler.Shared.Variables;

public sealed partial class FormulaEvaluator
{
    private readonly CalendarRegistry _calendars;

    public FormulaEvaluator(CalendarRegistry? calendars = null)
    {
        _calendars = calendars ?? new CalendarRegistry();
    }

    public VariableValue Evaluate(
        string expression,
        DateOnly referenceDate,
        IReadOnlyDictionary<string, VariableValue>? variables = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new FormulaEvaluationException("Formula expression cannot be empty.");
        }

        var tokens = Tokenize(expression);
        var parser = new Parser(tokens, referenceDate, _calendars, variables);
        var result = parser.ParseExpression();
        if (!parser.IsAtEnd)
        {
            throw new FormulaEvaluationException($"Unexpected token '{parser.Current.Text}' in formula '{expression}'.");
        }

        return result;
    }

    public string Interpolate(
        string template,
        IReadOnlyDictionary<string, VariableValue> variables)
    {
        if (string.IsNullOrEmpty(template))
        {
            return template;
        }

        return TemplateVarRegex().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            return variables.TryGetValue(name, out var val) ? val.AsString() : match.Value;
        });
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex TemplateVarRegex();

    private enum TokenKind { Number, String, Identifier, Plus, Minus, Star, Slash, Percent, LParen, RParen, Comma, Eof }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string input)
    {
        var tokens = new List<Token>();
        var i = 0;

        while (i < input.Length)
        {
            var ch = input[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (char.IsDigit(ch))
            {
                var start = i;
                while (i < input.Length && char.IsDigit(input[i]))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Number, input[start..i]));
                continue;
            }

            if (ch is '\'' or '"')
            {
                var quote = ch;
                i++;
                var sb = new StringBuilder();
                while (i < input.Length && input[i] != quote)
                {
                    if (input[i] == '\\' && i + 1 < input.Length)
                    {
                        i++;
                    }

                    sb.Append(input[i]);
                    i++;
                }

                if (i >= input.Length)
                {
                    throw new FormulaEvaluationException($"Unterminated string literal in formula '{input}'.");
                }

                i++; // consume closing quote
                tokens.Add(new Token(TokenKind.String, sb.ToString()));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Identifier, input[start..i]));
                continue;
            }

            switch (ch)
            {
                case '+': tokens.Add(new Token(TokenKind.Plus, "+")); i++; break;
                case '-': tokens.Add(new Token(TokenKind.Minus, "-")); i++; break;
                case '*': tokens.Add(new Token(TokenKind.Star, "*")); i++; break;
                case '/': tokens.Add(new Token(TokenKind.Slash, "/")); i++; break;
                case '%': tokens.Add(new Token(TokenKind.Percent, "%")); i++; break;
                case '(': tokens.Add(new Token(TokenKind.LParen, "(")); i++; break;
                case ')': tokens.Add(new Token(TokenKind.RParen, ")")); i++; break;
                case ',': tokens.Add(new Token(TokenKind.Comma, ",")); i++; break;
                default:
                    throw new FormulaEvaluationException($"Unexpected character '{ch}' at position {i} in formula '{input}'.");
            }
        }

        tokens.Add(new Token(TokenKind.Eof, string.Empty));
        return tokens;
    }

    private sealed class Parser(
        List<Token> tokens,
        DateOnly referenceDate,
        CalendarRegistry calendars,
        IReadOnlyDictionary<string, VariableValue>? variables)
    {
        private int _pos;

        public Token Current => _pos < tokens.Count ? tokens[_pos] : tokens[^1];
        public bool IsAtEnd => Current.Kind == TokenKind.Eof;

        private Token Advance()
        {
            var token = Current;
            if (_pos < tokens.Count - 1)
            {
                _pos++;
            }

            return token;
        }

        public VariableValue ParseExpression() => ParseAdditive();

        private VariableValue ParseAdditive()
        {
            var left = ParseMultiplicative();

            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var op = Advance().Kind;
                var right = ParseMultiplicative();

                if (op == TokenKind.Plus)
                {
                    if (left.Type == VariableType.String || right.Type == VariableType.String)
                    {
                        left = new VariableValue(VariableType.String, left.AsString() + right.AsString());
                    }
                    else if (left.Type == VariableType.Date && right.Type == VariableType.Integer)
                    {
                        left = new VariableValue(VariableType.Date, left.AsDate().AddDays((int)right.AsInt()));
                    }
                    else
                    {
                        left = new VariableValue(VariableType.Integer, left.AsInt() + right.AsInt());
                    }
                }
                else
                {
                    if (left.Type == VariableType.Date && right.Type == VariableType.Integer)
                    {
                        left = new VariableValue(VariableType.Date, left.AsDate().AddDays(-(int)right.AsInt()));
                    }
                    else
                    {
                        left = new VariableValue(VariableType.Integer, left.AsInt() - right.AsInt());
                    }
                }
            }

            return left;
        }

        private VariableValue ParseMultiplicative()
        {
            var left = ParseUnary();

            while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                var op = Advance().Kind;
                var right = ParseUnary();
                var l = left.AsInt();
                var r = right.AsInt();

                left = op switch
                {
                    TokenKind.Star => new VariableValue(VariableType.Integer, l * r),
                    TokenKind.Slash => r == 0
                        ? throw new FormulaEvaluationException("Division by zero in formula.")
                        : new VariableValue(VariableType.Integer, l / r),
                    TokenKind.Percent => r == 0
                        ? throw new FormulaEvaluationException("Modulo by zero in formula.")
                        : new VariableValue(VariableType.Integer, l % r),
                    _ => throw new FormulaEvaluationException($"Unsupported operator '{op}'.")
                };
            }

            return left;
        }

        private VariableValue ParseUnary()
        {
            if (Current.Kind == TokenKind.Minus)
            {
                Advance();
                var operand = ParseUnary();
                return new VariableValue(VariableType.Integer, -operand.AsInt());
            }

            if (Current.Kind == TokenKind.Plus)
            {
                Advance();
                return ParseUnary();
            }

            return ParsePrimary();
        }

        private VariableValue ParsePrimary()
        {
            var token = Current;

            switch (token.Kind)
            {
                case TokenKind.Number:
                    Advance();
                    return new VariableValue(VariableType.Integer, long.Parse(token.Text, CultureInfo.InvariantCulture));

                case TokenKind.String:
                    Advance();
                    return new VariableValue(VariableType.String, token.Text);

                case TokenKind.LParen:
                    Advance();
                    var expr = ParseExpression();
                    if (Current.Kind != TokenKind.RParen)
                    {
                        throw new FormulaEvaluationException("Expected closing parenthesis ')'.");
                    }

                    Advance();
                    return expr;

                case TokenKind.Identifier:
                    return ParseIdentifierOrCall();

                default:
                    throw new FormulaEvaluationException($"Unexpected token '{token.Text}' in formula.");
            }
        }

        private VariableValue ParseIdentifierOrCall()
        {
            var ident = Advance().Text;
            var lower = ident.ToLowerInvariant();

            // Support shorthand t-n / t+n and biz_t-n / biz_t+n (optionally followed by ('CAL'))
            if (lower is "t" or "biz_t" && Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var sign = Advance().Kind == TokenKind.Minus ? -1 : 1;
                var offsetVal = ParseUnary();
                var offset = sign * (int)offsetVal.AsInt();

                string? calCode = null;
                if (lower == "biz_t" && Current.Kind == TokenKind.LParen)
                {
                    var args = ParseArgumentList();
                    if (args.Count > 0)
                    {
                        calCode = args[0].AsString();
                    }
                }

                return lower == "t"
                    ? new VariableValue(VariableType.Date, CalendarDateMath.AddDays(referenceDate, offset))
                    : new VariableValue(VariableType.Date, calendars.Get(calCode).AddBusinessDays(referenceDate, offset));
            }

            if (Current.Kind == TokenKind.LParen)
            {
                var args = ParseArgumentList();
                return EvaluateFunction(lower, args);
            }

            // Parameterless date/business functions
            if (TryEvaluateZeroArgFunction(lower, out var fnResult))
            {
                return fnResult;
            }

            // Variable lookup
            if (variables is not null && variables.TryGetValue(ident, out var variableValue))
            {
                return variableValue;
            }

            throw new FormulaEvaluationException($"Unknown identifier or variable '{ident}'.");
        }

        private List<VariableValue> ParseArgumentList()
        {
            if (Current.Kind != TokenKind.LParen)
            {
                throw new FormulaEvaluationException("Expected '('.");
            }

            Advance();
            var args = new List<VariableValue>();
            if (Current.Kind != TokenKind.RParen)
            {
                args.Add(ParseExpression());
                while (Current.Kind == TokenKind.Comma)
                {
                    Advance();
                    args.Add(ParseExpression());
                }
            }

            if (Current.Kind != TokenKind.RParen)
            {
                throw new FormulaEvaluationException("Expected closing parenthesis ')'.");
            }

            Advance();
            return args;
        }

        private bool TryEvaluateZeroArgFunction(string name, out VariableValue result)
        {
            switch (name)
            {
                case "today":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.Today(referenceDate));
                    return true;
                case "yesterday":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.Yesterday(referenceDate));
                    return true;
                case "prev_month_start":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevMonthStart(referenceDate));
                    return true;
                case "prev_month_end":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevMonthEnd(referenceDate));
                    return true;
                case "prev_quarter_start":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevQuarterStart(referenceDate));
                    return true;
                case "prev_quarter_end":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevQuarterEnd(referenceDate));
                    return true;
                case "prev_year_start":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevYearStart(referenceDate));
                    return true;
                case "prev_year_end":
                    result = new VariableValue(VariableType.Date, CalendarDateMath.PrevYearEnd(referenceDate));
                    return true;
                case "biz_today":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetBusinessToday(referenceDate));
                    return true;
                case "biz_prev":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessDay(referenceDate));
                    return true;
                case "prev_biz_month_start":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessMonthStart(referenceDate));
                    return true;
                case "prev_biz_month_end":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessMonthEnd(referenceDate));
                    return true;
                case "prev_biz_quarter_start":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessQuarterStart(referenceDate));
                    return true;
                case "prev_biz_quarter_end":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessQuarterEnd(referenceDate));
                    return true;
                case "prev_biz_year_start":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessYearStart(referenceDate));
                    return true;
                case "prev_biz_year_end":
                    result = new VariableValue(VariableType.Date, calendars.Get().GetPreviousBusinessYearEnd(referenceDate));
                    return true;
                default:
                    result = default!;
                    return false;
            }
        }

        private VariableValue EvaluateFunction(string name, List<VariableValue> args)
        {
            string? OptionalCal(int index) => args.Count > index ? args[index].AsString() : null;

            return name switch
            {
                "today" => new VariableValue(VariableType.Date, CalendarDateMath.Today(referenceDate)),
                "yesterday" => new VariableValue(VariableType.Date, CalendarDateMath.Yesterday(referenceDate)),
                "t" => args.Count >= 1
                    ? new VariableValue(VariableType.Date, CalendarDateMath.AddDays(referenceDate, (int)args[0].AsInt()))
                    : throw new FormulaEvaluationException("Function 't' requires an integer offset."),
                "prev_month_start" => new VariableValue(VariableType.Date, CalendarDateMath.PrevMonthStart(referenceDate)),
                "prev_month_end" => new VariableValue(VariableType.Date, CalendarDateMath.PrevMonthEnd(referenceDate)),
                "prev_quarter_start" => new VariableValue(VariableType.Date, CalendarDateMath.PrevQuarterStart(referenceDate)),
                "prev_quarter_end" => new VariableValue(VariableType.Date, CalendarDateMath.PrevQuarterEnd(referenceDate)),
                "prev_year_start" => new VariableValue(VariableType.Date, CalendarDateMath.PrevYearStart(referenceDate)),
                "prev_year_end" => new VariableValue(VariableType.Date, CalendarDateMath.PrevYearEnd(referenceDate)),

                "biz_today" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetBusinessToday(referenceDate)),
                "biz_prev" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessDay(referenceDate)),
                "biz_t" => args.Count >= 1
                    ? new VariableValue(VariableType.Date, calendars.Get(OptionalCal(1)).AddBusinessDays(referenceDate, (int)args[0].AsInt()))
                    : throw new FormulaEvaluationException("Function 'biz_t' requires an integer offset."),
                "prev_biz_month_start" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessMonthStart(referenceDate)),
                "prev_biz_month_end" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessMonthEnd(referenceDate)),
                "prev_biz_quarter_start" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessQuarterStart(referenceDate)),
                "prev_biz_quarter_end" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessQuarterEnd(referenceDate)),
                "prev_biz_year_start" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessYearStart(referenceDate)),
                "prev_biz_year_end" => new VariableValue(VariableType.Date, calendars.Get(OptionalCal(0)).GetPreviousBusinessYearEnd(referenceDate)),

                "concat" => new VariableValue(VariableType.String, string.Concat(args.Select(a => a.AsString()))),
                "format" => args.Count >= 2
                    ? new VariableValue(VariableType.String, args[0].Format(args[1].AsString()))
                    : throw new FormulaEvaluationException("Function 'format' requires (value, formatString)."),
                "upper" => args.Count == 1
                    ? new VariableValue(VariableType.String, args[0].AsString().ToUpperInvariant())
                    : throw new FormulaEvaluationException("Function 'upper' requires 1 argument."),
                "lower" => args.Count == 1
                    ? new VariableValue(VariableType.String, args[0].AsString().ToLowerInvariant())
                    : throw new FormulaEvaluationException("Function 'lower' requires 1 argument."),
                "substring" => EvaluateSubstring(args),

                _ => throw new FormulaEvaluationException($"Unknown function '{name}'.")
            };
        }

        private static VariableValue EvaluateSubstring(List<VariableValue> args)
        {
            if (args.Count is < 2 or > 3)
            {
                throw new FormulaEvaluationException("Function 'substring' requires (string, start[, length]).");
            }

            var str = args[0].AsString();
            var start = (int)args[1].AsInt();
            if (start < 0 || start > str.Length)
            {
                throw new FormulaEvaluationException($"Substring start index {start} is out of range for string of length {str.Length}.");
            }

            if (args.Count == 3)
            {
                var length = (int)args[2].AsInt();
                if (length < 0 || start + length > str.Length)
                {
                    throw new FormulaEvaluationException($"Substring length {length} from index {start} exceeds string length {str.Length}.");
                }

                return new VariableValue(VariableType.String, str.Substring(start, length));
            }

            return new VariableValue(VariableType.String, str[start..]);
        }
    }
}
