using System.Collections.Frozen;

namespace PreviewClone.QuickLook.Content;

/// <summary>What a piece of source code is.</summary>
public enum CodeTokenKind
{
    /// <summary>Everything else.</summary>
    Plain,

    /// <summary>A word of the language.</summary>
    Keyword,

    /// <summary>A name that the language or its library defines, or a type.</summary>
    Type,

    /// <summary>A text.</summary>
    Text,

    /// <summary>A number.</summary>
    Number,

    /// <summary>A comment.</summary>
    Comment,

    /// <summary>A tag, a section or a key.</summary>
    Tag,

    /// <summary>An attribute or a directive.</summary>
    Attribute,

    /// <summary>A line that was added (in a list of changes).</summary>
    Added,

    /// <summary>A line that was removed.</summary>
    Removed,
}

/// <summary>A coloured piece of a line.</summary>
/// <param name="Start">The first character.</param>
/// <param name="Length">How many characters.</param>
/// <param name="Kind">What it is.</param>
public readonly record struct CodeToken(int Start, int Length, CodeTokenKind Kind);

/// <summary>
/// Colours source code line by line. The state between two lines is one number, so that a file can be coloured from any line whose
/// state is known.
/// </summary>
public sealed class CodeHighlighter
{
    private enum Family
    {
        None,
        Code,
        Markup,
        Data,
        Ini,
        Diff,
        Css,
    }

    private static readonly FrozenDictionary<string, CodeHighlighter> s_all = Build();
    private readonly Family _family;
    private readonly FrozenSet<string> _keywords;
    private readonly FrozenSet<string> _types;
    private readonly string[] _lineComments;
    private readonly (string Open, string Close)[] _blocks;
    private readonly string _quotes;
    private readonly bool _ignoresCase;

    private CodeHighlighter(Family family, string keywords = "", string types = "", string lineComments = "", string blockComments = "", string quotes = "\"'", bool ignoresCase = false)
    {
        _family = family;
        _ignoresCase = ignoresCase;
        var comparer = ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _keywords = keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(comparer);
        _types = types.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(comparer);
        _lineComments = lineComments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var parts = blockComments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _blocks = [.. parts.Chunk(2).Where(p => p.Length == 2).Select(p => (p[0], p[1]))];
        _quotes = quotes;
    }

    /// <summary>Gets a highlighter that colours nothing.</summary>
    public static CodeHighlighter Plain { get; } = new(Family.None);

    /// <summary>Returns the highlighter for a language or a file.</summary>
    /// <param name="name">The name of the language, an extension with or without its dot, or a file name.</param>
    /// <returns>The highlighter; <see cref="Plain"/> for an unknown language.</returns>
    public static CodeHighlighter For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var key = Path.GetFileName(name).ToUpperInvariant();
        if (key.LastIndexOf('.') is >= 0 and var dot && dot < key.Length - 1)
        {
            key = key[(dot + 1)..];
        }

        return s_all.GetValueOrDefault(key.Trim(), Plain);
    }

    /// <summary>Colours a line.</summary>
    /// <param name="line">The line.</param>
    /// <param name="state">The state after the line before; 0 at the beginning.</param>
    /// <param name="tokens">Receives the coloured pieces from left to right, or <see langword="null"/> when only the state matters.</param>
    /// <returns>The state after this line.</returns>
    public int Next(string line, int state, List<CodeToken>? tokens)
    {
        ArgumentNullException.ThrowIfNull(line);
        return _family switch
        {
            Family.Code or Family.Css => NextCode(line, state, tokens),
            Family.Markup => NextMarkup(line, state, tokens),
            Family.Data => NextData(line, tokens),
            Family.Ini => NextIni(line, tokens),
            Family.Diff => NextDiff(line, tokens),
            _ => 0,
        };
    }

    // State: 0, or 1 + the block comment that is open, or 100 + the character of an open text of several lines.
    private int NextCode(string line, int state, List<CodeToken>? tokens)
    {
        var i = 0;
        if (state is > 0 and < 100)
        {
            var close = _blocks[state - 1].Close;
            var end = line.IndexOf(close, StringComparison.Ordinal);
            if (end < 0)
            {
                Add(0, line.Length, CodeTokenKind.Comment);
                return state;
            }

            i = end + close.Length;
            Add(0, i, CodeTokenKind.Comment);
        }
        else if (state >= 100)
        {
            var close = ClosingOf(state);
            var end = FindEnd(line, 0, close);
            if (end < 0)
            {
                Add(0, line.Length, CodeTokenKind.Text);
                return state;
            }

            i = end;
            Add(0, i, CodeTokenKind.Text);
        }

        while (i < line.Length)
        {
            var c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (IsLineComment(line, i))
            {
                Add(i, line.Length - i, CodeTokenKind.Comment);
                return 0;
            }

            var block = Array.FindIndex(_blocks, b => string.CompareOrdinal(line, i, b.Open, 0, b.Open.Length) == 0);
            if (block >= 0)
            {
                var end = line.IndexOf(_blocks[block].Close, i + _blocks[block].Open.Length, StringComparison.Ordinal);
                var stop = end < 0 ? line.Length : end + _blocks[block].Close.Length;
                Add(i, stop - i, CodeTokenKind.Comment);
                if (end < 0)
                {
                    return block + 1;
                }

                i = stop;
                continue;
            }

            if (_quotes.Contains(c, StringComparison.Ordinal))
            {
                var isTriple = c != '`' && i + 2 < line.Length && line[i + 1] == c && line[i + 2] == c;
                var open = isTriple ? 100 + 1000 + c : 100 + c;
                var end = FindEnd(line, i + (isTriple ? 3 : 1), ClosingOf(open));
                if (end < 0)
                {
                    Add(i, line.Length - i, CodeTokenKind.Text);
                    return isTriple || c == '`' ? open : 0; // other texts end with their line
                }

                Add(i, end - i, CodeTokenKind.Text);
                i = end;
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < line.Length && char.IsAsciiDigit(line[i + 1])) || (_family == Family.Css && c == '#' && i + 1 < line.Length && char.IsAsciiHexDigit(line[i + 1])))
            {
                var start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '.' or '_' or '%' || (line[i] is '+' or '-' && line[i - 1] is 'e' or 'E' && !line.AsSpan(start).StartsWith("0x", StringComparison.OrdinalIgnoreCase))))
                {
                    i++;
                }

                Add(start, i - start, CodeTokenKind.Number);
                continue;
            }

            if (char.IsLetter(c) || c is '_' or '@' or '$' or '#' || (_family == Family.Css && c is '.' or '-'))
            {
                var start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_' || (_family == Family.Css && line[i] == '-')))
                {
                    i++;
                }

                AddWord(line, start, i);
                continue;
            }

            i++;
        }

        return 0;

        void Add(int start, int length, CodeTokenKind kind)
        {
            if (length > 0)
            {
                tokens?.Add(new CodeToken(start, length, kind));
            }
        }

        void AddWord(string text, int start, int end)
        {
            if (tokens is null)
            {
                return;
            }

            var word = text[start..end];
            var next = end;
            while (next < text.Length && text[next] == ' ')
            {
                next++;
            }

            var kind = _keywords.Contains(word) ? CodeTokenKind.Keyword
                : _types.Contains(word) ? CodeTokenKind.Type
                : _family == Family.Css ? next < text.Length && text[next] == ':' && !text.AsSpan(next).Contains('{') ? CodeTokenKind.Attribute : word[0] is '.' or '#' or '@' ? CodeTokenKind.Tag : CodeTokenKind.Plain
                : word[0] is '@' or '#' ? CodeTokenKind.Attribute
                : word[0] == '$' ? CodeTokenKind.Tag
                : !_ignoresCase && word.Length > 1 && char.IsUpper(word[0]) && word.AsSpan(1).IndexOfAnyInRange('a', 'z') >= 0 ? CodeTokenKind.Type
                : CodeTokenKind.Plain;
            if (kind != CodeTokenKind.Plain)
            {
                tokens.Add(new CodeToken(start, end - start, kind));
            }
        }
    }

    private static string ClosingOf(int state) => state >= 1100 ? new string((char)(state - 1100), 3) : ((char)(state - 100)).ToString();

    /// <summary>Returns the position after the end of a text, or -1.</summary>
    private static int FindEnd(string line, int from, string close)
    {
        for (var i = from; i <= line.Length - close.Length; i++)
        {
            if (line[i] == '\\' && close.Length == 1)
            {
                i++;
            }
            else if (string.CompareOrdinal(line, i, close, 0, close.Length) == 0)
            {
                return i + close.Length;
            }
        }

        return -1;
    }

    private bool IsLineComment(string line, int i)
    {
        foreach (var comment in _lineComments)
        {
            if (string.Compare(line, i, comment, 0, comment.Length, _ignoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0)
            {
                // "#" begins a comment in a shell only at the beginning of a word, and "REM" is a whole word.
                return comment switch
                {
                    "#" => i == 0 || !char.IsLetterOrDigit(line[i - 1]) && line[i - 1] is not ('$' or '{' or '&'),
                    "REM" => i + 3 == line.Length || line[i + 3] == ' ',
                    _ => true,
                };
            }
        }

        return false;
    }

    // State: 0 outside of tags, 1 inside a comment, 2 inside a tag, 3 inside CDATA, 4 and 5 inside a value with " or '.
    private static int NextMarkup(string line, int state, List<CodeToken>? tokens)
    {
        var i = 0;
        while (i < line.Length)
        {
            switch (state)
            {
                case 1 or 3:
                    var close = state == 1 ? "-->" : "]]>";
                    var end = line.IndexOf(close, i, StringComparison.Ordinal);
                    var stop = end < 0 ? line.Length : end + 3;
                    Add(i, stop - i, state == 1 ? CodeTokenKind.Comment : CodeTokenKind.Text);
                    i = stop;
                    state = end < 0 ? state : 0;
                    break;
                case 4 or 5:
                    var quote = line.IndexOf(state == 4 ? '"' : '\'', i);
                    stop = quote < 0 ? line.Length : quote + 1;
                    Add(i, stop - i, CodeTokenKind.Text);
                    i = stop;
                    state = quote < 0 ? state : 2;
                    break;
                case 2:
                    if (line[i] is '"' or '\'')
                    {
                        var ends = line.IndexOf(line[i], i + 1);
                        stop = ends < 0 ? line.Length : ends + 1;
                        Add(i, stop - i, CodeTokenKind.Text);
                        state = ends < 0 ? line[i] == '"' ? 4 : 5 : 2;
                        i = stop;
                    }
                    else if (line[i] == '>')
                    {
                        Add(i++, 1, CodeTokenKind.Tag);
                        state = 0;
                    }
                    else if (IsName(line[i]))
                    {
                        var start = i;
                        while (i < line.Length && IsName(line[i]))
                        {
                            i++;
                        }

                        Add(start, i - start, CodeTokenKind.Attribute);
                    }
                    else
                    {
                        i++;
                    }

                    break;
                default:
                    var open = line.IndexOf('<', i);
                    if (open < 0)
                    {
                        return 0;
                    }

                    if (string.CompareOrdinal(line, open, "<!--", 0, 4) == 0)
                    {
                        state = 1;
                        i = open;
                    }
                    else if (string.CompareOrdinal(line, open, "<![CDATA[", 0, 9) == 0)
                    {
                        state = 3;
                        i = open;
                    }
                    else if (open + 1 < line.Length && (IsName(line[open + 1]) || line[open + 1] is '/' or '!' or '?'))
                    {
                        i = open + 1;
                        while (i < line.Length && (IsName(line[i]) || (i == open + 1 && line[i] is '/' or '!' or '?')))
                        {
                            i++;
                        }

                        Add(open, i - open, CodeTokenKind.Tag);
                        state = 2;
                    }
                    else
                    {
                        i = open + 1;
                    }

                    break;
            }
        }

        return state;

        void Add(int start, int length, CodeTokenKind kind)
        {
            if (length > 0)
            {
                tokens?.Add(new CodeToken(start, length, kind));
            }
        }

        static bool IsName(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or ':' or '.';
    }

    /// <summary>JSON: a text in front of a colon is a key.</summary>
    private static int NextData(string line, List<CodeToken>? tokens)
    {
        for (var i = 0; tokens is not null && i < line.Length;)
        {
            var c = line[i];
            var start = i;
            if (c is '"' or '\'')
            {
                var end = FindEnd(line, i + 1, c.ToString());
                i = end < 0 ? line.Length : end;
                var next = i;
                while (next < line.Length && line[next] == ' ')
                {
                    next++;
                }

                tokens.Add(new CodeToken(start, i - start, next < line.Length && line[next] == ':' ? CodeTokenKind.Tag : CodeTokenKind.Text));
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] is '/' or '*')
            {
                tokens.Add(new CodeToken(start, line.Length - start, CodeTokenKind.Comment));
                break;
            }
            else if (char.IsAsciiDigit(c) || (c == '-' && i + 1 < line.Length && char.IsAsciiDigit(line[i + 1])))
            {
                while (++i < line.Length && (char.IsAsciiLetterOrDigit(line[i]) || line[i] is '.' or '+' or '-'))
                {
                }

                tokens.Add(new CodeToken(start, i - start, CodeTokenKind.Number));
            }
            else if (char.IsAsciiLetter(c))
            {
                while (++i < line.Length && char.IsAsciiLetterOrDigit(line[i]))
                {
                }

                tokens.Add(new CodeToken(start, i - start, CodeTokenKind.Keyword));
            }
            else
            {
                i++;
            }
        }

        return 0;
    }

    /// <summary>INI, TOML, YAML and the like: sections, keys and values.</summary>
    private static int NextIni(string line, List<CodeToken>? tokens)
    {
        if (tokens is null)
        {
            return 0;
        }

        var start = 0;
        while (start < line.Length && line[start] is ' ' or '\t')
        {
            start++;
        }

        if (start < line.Length && line[start] == '-' && start + 1 < line.Length && line[start + 1] == ' ')
        {
            start += 2;
        }

        if (start >= line.Length)
        {
            return 0;
        }

        if (line[start] is '#' or ';')
        {
            tokens.Add(new CodeToken(start, line.Length - start, CodeTokenKind.Comment));
            return 0;
        }

        if (line[start] == '[')
        {
            tokens.Add(new CodeToken(start, line.Length - start, CodeTokenKind.Tag));
            return 0;
        }

        var separator = -1;
        for (var i = start; i < line.Length; i++)
        {
            if (line[i] == '=' || (line[i] == ':' && (i + 1 == line.Length || line[i + 1] == ' ')))
            {
                separator = i;
                break;
            }
        }

        if (separator > start)
        {
            tokens.Add(new CodeToken(start, separator - start, CodeTokenKind.Attribute));
        }

        var value = separator < 0 ? start : separator + 1;
        var comment = line.IndexOf(" #", value, StringComparison.Ordinal);
        var end = comment < 0 ? line.Length : comment;
        while (value < end && line[value] == ' ')
        {
            value++;
        }

        if (value < end && separator >= 0)
        {
            var text = line.AsSpan(value, end - value).TrimEnd();
            var kind = text.Length > 0 && (char.IsAsciiDigit(text[0]) || (text[0] == '-' && text.Length > 1 && char.IsAsciiDigit(text[1]))) ? CodeTokenKind.Number
                : text is "true" or "false" or "null" or "yes" or "no" or "on" or "off" ? CodeTokenKind.Keyword
                : CodeTokenKind.Text;
            tokens.Add(new CodeToken(value, text.Length, kind));
        }

        if (comment >= 0)
        {
            tokens.Add(new CodeToken(comment + 1, line.Length - comment - 1, CodeTokenKind.Comment));
        }

        return 0;
    }

    private static int NextDiff(string line, List<CodeToken>? tokens)
    {
        if (line.Length > 0 && tokens is not null)
        {
            CodeTokenKind? kind = line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("diff ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal) ? CodeTokenKind.Tag
                : line[0] == '+' ? CodeTokenKind.Added
                : line[0] == '-' ? CodeTokenKind.Removed
                : line[0] == '@' ? CodeTokenKind.Attribute
                : null;
            if (kind is { } value)
            {
                tokens.Add(new CodeToken(0, line.Length, value));
            }
        }

        return 0;
    }

    private static FrozenDictionary<string, CodeHighlighter> Build()
    {
        var all = new Dictionary<string, CodeHighlighter>(StringComparer.Ordinal);
        const string C = "// ", Blocks = "/* */";
        Set("CS CSX CSHARP C#", new CodeHighlighter(Family.Code, "abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern false file finally fixed for foreach from get global goto if implicit in init interface internal is lock nameof namespace new not null operator or and out override params partial private protected public readonly record ref required return sealed select set sizeof stackalloc static struct switch this throw true try typeof unchecked unsafe using value var virtual volatile when where while with yield", "bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort void", C, Blocks));
        Set("C H CC CPP CXX HPP HXX C++ M MM INO", new CodeHighlighter(Family.Code, "alignas alignof asm auto break case catch class co_await co_return co_yield concept const consteval constexpr constinit const_cast continue decltype default delete do dynamic_cast else enum explicit export extern false final for friend goto if inline mutable namespace new noexcept nullptr operator override private protected public register reinterpret_cast requires return sizeof static static_assert static_cast struct switch template this thread_local throw true try typedef typeid typename union using virtual volatile while", "bool char char8_t char16_t char32_t double float int long short signed size_t unsigned void wchar_t int8_t int16_t int32_t int64_t uint8_t uint16_t uint32_t uint64_t id BOOL", C, Blocks));
        Set("HLSL HLSLI GLSL VERT FRAG", new CodeHighlighter(Family.Code, "break case cbuffer const continue default discard do else false for groupshared if in inout layout out precision register return static struct switch true uniform varying while", "bool bool2 bool3 bool4 double float float2 float3 float4 float2x2 float3x3 float4x4 half int int2 int3 int4 mat2 mat3 mat4 sampler sampler2D uint uint2 uint3 uint4 vec2 vec3 vec4 void Texture2D RWTexture2D StructuredBuffer SamplerState", C, Blocks));
        Set("JS MJS CJS JSX TS TSX VUE JAVASCRIPT TYPESCRIPT", new CodeHighlighter(Family.Code, "abstract any as async await break case catch class const continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface is keyof let namespace new null of package private protected public readonly return satisfies set static super switch this throw true try type typeof undefined var void while with yield", "Array Boolean Date Error Map Math Number Object Promise RegExp Set String Symbol boolean never number string unknown bigint", C, Blocks, "\"'`"));
        Set("JAVA KT KTS KOTLIN SCALA GRADLE GROOVY", new CodeHighlighter(Family.Code, "abstract as assert break by case catch class companion const continue data def default do else enum extends false final finally for fun goto if implements import in init instanceof interface internal is lateinit lazy match native new null object open operator out override package private protected public record return sealed static strictfp super suspend switch synchronized this throw throws trait transient true try typealias val var vararg void volatile when where while with yield", "boolean byte char double float int long short String Int Long Double Float Boolean Unit Any Object List Map Set", C, Blocks));
        Set("SWIFT", new CodeHighlighter(Family.Code, "actor any as associatedtype async await break case catch class continue convenience default defer deinit didSet do dynamic else enum extension fallthrough false fileprivate final for func get guard if import in indirect init inout internal is isolated lazy let mutating nil nonisolated open operator optional override private protocol public repeat required rethrows return self Self set some static struct subscript super switch throw throws true try typealias unowned var weak where while willSet", "Any Array Bool Character Data Dictionary Double Float Int Optional Set String UInt Void", C, Blocks));
        Set("GO", new CodeHighlighter(Family.Code, "break case chan const continue default defer else fallthrough false for func go goto if import interface iota map nil package range return select struct switch true type var", "any bool byte complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint uint8 uint16 uint32 uint64 uintptr", C, Blocks, "\"'`"));
        Set("RS RUST", new CodeHighlighter(Family.Code, "as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait true type union unsafe use where while", "bool char f32 f64 i8 i16 i32 i64 i128 isize str u8 u16 u32 u64 u128 usize Box Option Result String Vec", C, Blocks, "\""));
        Set("PHP", new CodeHighlighter(Family.Code, "abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty enum extends false final finally fn for foreach function global if implements include include_once instanceof interface isset list match namespace new null or print private protected public readonly require require_once return static switch throw trait true try unset use var while yield", "bool float int mixed object string void", "// #", Blocks));
        Set("DART", new CodeHighlighter(Family.Code, "abstract as assert async await base break case catch class const continue covariant default deferred do dynamic else enum export extends extension external factory false final finally for get if implements import in interface is late library mixin new null on operator part required rethrow return sealed set static super switch sync this throw true try typedef var void when while with yield", "bool double int num String List Map Set Future Stream Object", C, Blocks));
        Set("PY PYW PYTHON", new CodeHighlighter(Family.Code, "and as assert async await break case class continue def del elif else except False finally for from global if import in is lambda match None nonlocal not or pass raise return True try while with yield", "bool bytes dict float int list object self set str tuple type print len range super", "#"));
        Set("RB RUBY", new CodeHighlighter(Family.Code, "alias and begin break case class def defined? do else elsif end ensure false for if in module next nil not or redo rescue retry return self super then true undef unless until when while yield require include attr_accessor attr_reader private protected public", "", "#", "=begin =end"));
        Set("PL PERL", new CodeHighlighter(Family.Code, "and cmp do else elsif eq for foreach ge given gt if last le lt my ne next no not or our package print return sub undef unless until use when while xor", "", "#"));
        Set("SH BASH ZSH SHELL CONSOLE ENV", new CodeHighlighter(Family.Code, "break case continue do done elif else esac exit export fi for function if in local readonly return select set shift source then trap unset until while", "alias awk cat cd chmod chown cp curl cut docker echo eval exec find git grep head kill ls make mkdir mv node npm npx pip printf pwd python read rm sed sort sudo tail tar tee test touch tr wget xargs", "#"));
        Set("PS1 PSM1 PSD1 POWERSHELL", new CodeHighlighter(Family.Code, "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function hidden if in param process return static switch throw trap try until using while", "", "#", "<# #>", ignoresCase: true));
        Set("BAT CMD", new CodeHighlighter(Family.Code, "call cd choice cls copy defined del dir do echo else endlocal errorlevel exist exit for goto if in md mkdir move not nul off on pause popd pushd rd ren rmdir set setlocal shift start title type xcopy", "", "REM ::", quotes: "\"", ignoresCase: true));
        Set("SQL", new CodeHighlighter(Family.Code, "add all alter and as asc begin between by case check column commit constraint create cross database default delete desc distinct drop else end exec exists foreign from full function group having if in index inner insert into is join key left like limit not null offset on or order outer primary procedure references return right rollback select set table then top transaction trigger union unique update values view when where with", "bigint binary bit blob boolean char date datetime decimal double float int integer numeric real smallint text time timestamp uuid varchar nvarchar", "--", Blocks, ignoresCase: true));
        Set("VB VBS VBA", new CodeHighlighter(Family.Code, "addhandler and andalso as byref byval call case catch class const continue declare default delegate dim do each else elseif end enum event exit false finally for friend function get handles if implements imports in inherits interface is isnot let lib loop me mod module mustinherit mustoverride mybase namespace new next not nothing of on operator option optional or orelse overloads overridable overrides partial private property protected public raiseevent readonly redim resume return select set shadows shared static step stop structure sub then throw to true try until using wend when while with withevents xor", "boolean byte char date decimal double integer long object short single string", "' REM", quotes: "\"", ignoresCase: true));
        Set("FS FSX F# FSHARP", new CodeHighlighter(Family.Code, "abstract and as assert async base begin class default delegate do done downcast downto elif else end exception extern false finally fixed for fun function global if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override private public rec return select static struct task then to true try type upcast use val void when while with yield", "bool byte char decimal double float int int64 list option seq string unit", C, "(* *)", quotes: "\""));
        Set("LUA", new CodeHighlighter(Family.Code, "and break do else elseif end false for function goto if in local nil not or repeat return then true until while", "", "--", "--[[ ]]"));
        Set("R", new CodeHighlighter(Family.Code, "break else FALSE for function if in Inf library NA NaN next NULL repeat require return TRUE while", "", "#"));
        Set("JL JULIA", new CodeHighlighter(Family.Code, "abstract baremodule begin break catch const continue do else elseif end export false finally for function global if import in let local macro module mutable quote return struct true try type using where while", "Bool Float32 Float64 Int Int32 Int64 String Vector Matrix", "#", "#= =#"));
        Set("TEX BIB LATEX", new CodeHighlighter(Family.Code, "", "", "%", quotes: ""));
        Set("CMAKE MAK MK MAKEFILE DOCKERFILE", new CodeHighlighter(Family.Code, "ADD ARG CMD COPY ENTRYPOINT ENV EXPOSE FROM HEALTHCHECK LABEL ONBUILD RUN SHELL STOPSIGNAL USER VOLUME WORKDIR AS add_executable add_library add_subdirectory cmake_minimum_required else elseif endforeach endfunction endif find_package foreach function if include install message project set target_compile_definitions target_include_directories target_link_libraries define endef export ifdef ifeq ifndef ifneq", "", "#"));
        Set("PROTO GRAPHQL TF HCL", new CodeHighlighter(Family.Code, "enum extend false fragment import input interface message mutation on oneof option optional package query repeated required reserved returns rpc scalar schema service subscription syntax true type union data locals module output provider resource terraform variable", "bool bytes double float int32 int64 string uint32 uint64 Boolean Float ID Int String map list object number", "// #", Blocks));
        Set("CSS SCSS LESS", new CodeHighlighter(Family.Css, "!important and from not only or to", "auto block bold center flex grid hidden inherit initial inline none normal relative absolute fixed sticky solid transparent", "", Blocks));
        Set("XML XAML XSD XSL XSLT CONFIG PROPS TARGETS CSPROJ VBPROJ FSPROJ VCXPROJ SLNX HTML HTM XHTML SVG PLIST MANIFEST RESX", new CodeHighlighter(Family.Markup));
        Set("JSON JSONC JSON5", new CodeHighlighter(Family.Data));
        Set("INI CFG CONF TOML YAML YML PROPERTIES REG INF EDITORCONFIG GITCONFIG DESKTOP", new CodeHighlighter(Family.Ini));
        Set("DIFF PATCH", new CodeHighlighter(Family.Diff));
        return all.ToFrozenDictionary(StringComparer.Ordinal);

        void Set(string names, CodeHighlighter highlighter)
        {
            foreach (var name in names.Split(' '))
            {
                all.Add(name, highlighter);
            }
        }
    }
}
