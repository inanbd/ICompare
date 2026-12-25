using ICompare.Core.Text;

namespace ICompare.Core.Syntax;

/// <summary>All languages that are known.</summary>
public static class Languages
{
    // Words that many languages share are repeated, because every list should be readable on its own.
    private const string CKeywords =
        "auto break case char const continue default do double else enum extern float for goto if inline int long register restrict return short signed sizeof "
        + "static struct switch typedef union unsigned void volatile while bool true false NULL _Alignas _Alignof _Atomic _Bool _Complex _Generic _Noreturn "
        + "_Static_assert _Thread_local size_t";

    private const string CppKeywords = CKeywords
        + " alignas alignof and asm bitand bitor catch char8_t char16_t char32_t class co_await co_return co_yield compl concept consteval constexpr constinit "
        + "const_cast decltype delete dynamic_cast explicit export final friend import module mutable namespace new noexcept not nullptr operator or override "
        + "private protected public reinterpret_cast requires static_assert static_cast template this thread_local throw try typeid typename using virtual "
        + "wchar_t xor";

    private const string JavaScriptKeywords =
        "abstract any as asserts async await boolean break case catch class const constructor continue debugger declare default delete do else enum export extends "
        + "false finally for from function get if implements import in infer instanceof interface is keyof let namespace never new null number object of override "
        + "package private protected public readonly return satisfies set static string super switch symbol this throw true try type typeof undefined unique "
        + "unknown using var void while with yield";

    private const string PhpKeywords =
        "abstract and array as bool break callable case catch class clone const continue declare default die do echo else elseif empty enddeclare endfor "
        + "endforeach endif endswitch endwhile enum exit extends false final finally float fn for foreach from function global goto if implements include "
        + "include_once instanceof insteadof int interface isset iterable list match mixed namespace never new null object or parent print private protected "
        + "public readonly require require_once return self static string switch throw trait true try unset use var void while xor yield";

    private const string SqlKeywords =
        "add after all alter always and any as asc authorization auto_increment backup before begin between bigint binary bit blob boolean break by cascade case "
        + "avg cast char character check clustered coalesce collate column commit concat constraint contains continue convert count create cross current current_date "
        + "current_time current_timestamp cursor database date datetime datetime2 datetimeoffset deallocate decimal declare default delete delimiter desc "
        + "describe distinct double drop else elsif end escape except exec execute exists exit explain extract false fetch file filter first float for foreign "
        + "from full function generated go goto grant group grouping handler having identity if ignore ilike image immediate in index inner inout insert instead "
        + "instr int integer intersect interval into is isolation join json jsonb key language last lateral left level like limit local lock longtext loop "
        + "materialized max mediumtext merge min money natural nchar next no nocount nocheck nonclustered not ntext null nullif number numeric nvarchar of off "
        + "offset on only open option or order out outer over partition percent plan pragma precision prepare primary print privileges proc procedure public "
        + "raise raiserror real recursive references references release rename repeatable replace restore restrict return returning returns revoke right role "
        + "rollback row rowcount rownum rows savepoint schema second select serial serializable session set show signal smalldatetime smallint smallmoney some "
        + "start statistics substring sum sysdate table tablesample temp temporary text then throw time timestamp timestamptz tinyint to top tran transaction "
        + "trigger true truncate try uncommitted union unique uniqueidentifier unlogged unsigned until update use user using uuid values varbinary varchar "
        + "varchar2 varying view virtual waitfor when where while window with within without work xml year zone";

    private static readonly StringRule DoubleQuotes = new("\""), SingleQuotes = new("'"), Char = new("'") { IsChar = true };
    private static readonly StringRule TripleQuotes = new("\"\"\"") { IsMultiline = true }, SingleTripleQuotes = new("'''") { IsMultiline = true };
    private static readonly StringRule OpenQuotes = new("\"") { IsMultiline = true }, OpenSingleQuotes = new("'") { IsMultiline = true };
    private static readonly StringRule RawBackticks = new("`") { IsMultiline = true, Escape = '\0' };

    /// <summary>Quotes that are doubled instead of having another sign before them.</summary>
    private static readonly StringRule DoubledQuotes = new("\"") { Escape = '\0', IsDoubled = true }, DoubledSingleQuotes = new("'") { Escape = '\0', IsDoubled = true };

    private static readonly CodeLanguage JavaScript = CreateJavaScript("JavaScript", ".js", ".mjs", ".cjs", ".jsx", ".es6");
    private static readonly CssLanguage Css = new("CSS", [".css"]);

    private static readonly CodeLanguage Php = new("PHP")
    {
        LineComments = ["//", "#"], NoComment = "#[", Strings = [OpenQuotes, OpenSingleQuotes, new("`")], HereDocs = HereDocs.Php, Variable = '$', Stop = "?>",
        IgnoresCase = true, Keywords = PhpKeywords,
    };

    private static readonly MarkupLanguage Xml = new(
        "XML",
        [
            ".xml", ".xaml", ".axaml", ".xsd", ".xsl", ".xslt", ".xlf", ".xliff", ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".wixproj", ".wxs", ".wxl", ".proj",
            ".props", ".targets", ".slnx", ".filters", ".config", ".resx", ".nuspec", ".manifest", ".svg", ".wsdl", ".plist", ".rss", ".atom", ".kml", ".gpx",
            ".dita", ".fxml", ".storyboard", ".xib", ".ruleset", ".settings", ".vsixmanifest", ".pubxml", ".runsettings", ".edmx", ".dbml", ".rdlc", ".rdl",
            ".classpath", ".project", ".iml", ".jrxml", ".tld", ".rels",
        ]);

    private static readonly MarkupLanguage Html = new(
        "HTML", [".html", ".htm", ".xhtml", ".shtml", ".vue", ".svelte", ".cshtml", ".razor", ".vbhtml", ".aspx", ".ascx", ".master", ".jsp", ".ejs", ".hbs", ".mustache"],
        JavaScript, Css);

    private static readonly CodeLanguage Python = new("Python", ".py", ".pyw", ".pyi", ".pyx", "SConstruct", "wscript")
    {
        LineComments = ["#"], BlockComments = [], Strings = [TripleQuotes, SingleTripleQuotes, DoubleQuotes, SingleQuotes], HasAnnotations = true,
        Keywords = "and as assert async await break case class continue def del elif else except False finally for from global if import in is lambda match None "
            + "nonlocal not or pass raise return self True try type while with yield",
    };

    private static readonly CodeLanguage Shell = new(
        "Shell", ".sh", ".bash", ".zsh", ".ksh", ".command", ".bashrc", ".bash_profile", ".bash_aliases", ".profile", ".zshrc", ".zprofile", ".envrc", "PKGBUILD")
    {
        LineComments = ["#"], SeparatesComments = true, BlockComments = [], Strings = [OpenQuotes, new("'") { IsMultiline = true, Escape = '\0' }],
        HereDocs = HereDocs.Shell, Variable = '$', Escape = '\\',
        Keywords = "alias break case cd continue declare do done echo elif else esac eval exec exit export fi for function getopts if in local printf read "
            + "readonly return select set shift source test then trap unset until while",
    };

    private static readonly CodeLanguage Ruby = new("Ruby", ".rb", ".rake", ".gemspec", ".ru", ".podspec", "Gemfile", "Rakefile", "Podfile", "Fastfile", "Vagrantfile")
    {
        LineComments = ["#"], BlockComments = [new("=begin", "=end", true)], NoComment = "#{", Strings = [DoubleQuotes, SingleQuotes, new("`")], HereDocs = HereDocs.Ruby, Variable = '@',
        Keywords = "alias and attr_accessor attr_reader attr_writer begin BEGIN break case class def defined do else elsif end END ensure extend false for if in "
            + "include loop module next nil not or private protected public raise redo require require_relative rescue retry return self super then true undef "
            + "unless until when while yield",
    };

    private static readonly CodeLanguage Perl = new("Perl", ".pl", ".pm", ".t", ".cgi")
    {
        LineComments = ["#"], SeparatesComments = true,
        BlockComments = [new("=", "=cut", true)], SpecialVariables = "\"'`#",
        Strings = [DoubleQuotes, SingleQuotes], HereDocs = HereDocs.Ruby, Variable = '$', Escape = '\\',
        Keywords = "and bless chomp cmp defined delete die do each else elsif eq eval exists exit for foreach ge gt if join keys last le length local lt map my "
            + "ne next no not open or our package pop print printf push qw redo ref require return scalar shift sort split sprintf sub substr undef unless "
            + "unshift until use values wantarray warn while xor",
    };

    /// <summary>In the order of their names.</summary>
    public static IReadOnlyList<Language> All { get; } =
    [
        new CodeLanguage("Batch", ".bat", ".cmd")
        {
            LineComments = ["::"], BlockComments = [], CommentWords = ["rem"], Strings = [new("\"") { Escape = '\0' }], Variable = '%', IgnoresCase = true,
            Keywords = "assoc call cd chdir cls copy defined del dir do echo else endlocal equ erase errorlevel exist exit for geq goto gtr if in leq lss md mkdir "
                + "move neq not nul off on path pause popd pushd rd ren rename rmdir set setlocal shift start title type xcopy",
        },
        new CodeLanguage("C", ".c") { Strings = [DoubleQuotes, SingleQuotes], HasDirectives = true, TextDirectives = ["error", "warning"], Keywords = CKeywords },
        new CodeLanguage("C#", ".cs", ".csx")
        {
            Strings = [new("@\"", "\"") { Escape = '\0', IsDoubled = true, IsMultiline = true }, new("$@\"", "\"") { Escape = '\0', IsDoubled = true, IsMultiline = true },
                new("@$\"", "\"") { Escape = '\0', IsDoubled = true, IsMultiline = true }, new("$\"", "\"") { HasHoles = true }, new("\"") { HasHoles = false }, Char],
            RawStrings = RawStrings.CSharp, HasDirectives = true, TextDirectives = ["region", "endregion", "error", "warning", "pragma"],
            Keywords = "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double dynamic else enum "
                + "event explicit extern false file finally fixed float for foreach from get global goto group if implicit in init int interface internal into is "
                + "join let lock long namespace new nint not null nuint object operator or orderby out override params partial private protected public readonly "
                + "record ref required return sbyte scoped sealed select set short sizeof stackalloc static string struct switch this throw true try typeof uint "
                + "ulong unchecked unsafe ushort using var virtual void volatile when where while with yield and",
        },
        new CodeLanguage("C++", ".cpp", ".cc", ".cxx", ".c++", ".h", ".hpp", ".hh", ".hxx", ".h++", ".inl", ".ipp", ".ixx", ".cppm", ".cu", ".ino")
        {
            Strings = [DoubleQuotes, SingleQuotes], RawStrings = RawStrings.Cpp, HasDirectives = true, TextDirectives = ["error", "warning"], Keywords = CppKeywords,
        },
        Css,
        new CodeLanguage("Dart", ".dart")
        {
            Strings = [TripleQuotes, SingleTripleQuotes, DoubleQuotes, SingleQuotes], NestsComments = true, HasAnnotations = true,
            Keywords = "abstract as assert async await base bool break case catch class const continue covariant default deferred do double dynamic else enum export "
                + "extends extension external factory false final finally for Function get hide if implements import in int interface is late library mixin new "
                + "null num on operator part required rethrow return sealed set show static String super switch sync this throw true try typedef var void when "
                + "while with yield",
        },
        new CodeLanguage("Dockerfile", "Dockerfile", "Containerfile", ".dockerfile")
        {
            LineComments = ["#"], SeparatesComments = true, BlockComments = [], Variable = '$',
            Keywords = "ADD ARG AS CMD COPY ENTRYPOINT ENV EXPOSE FROM HEALTHCHECK LABEL MAINTAINER ONBUILD RUN SHELL STOPSIGNAL USER VOLUME WORKDIR",
        },
        new CodeLanguage("F#", ".fs", ".fsx", ".fsi")
        {
            BlockComments = [new("(*", "*)")], NestsComments = true, HasDirectives = true, Strings = [TripleQuotes with { Escape = '\0' }, OpenQuotes, Char],
            Keywords = "abstract and as assert async base begin bool byte class decimal default delegate do done downcast downto elif else end exception extern false "
                + "finally fixed float for fun function global if in inherit inline int interface internal lazy let match member module mutable namespace new not "
                + "null of open or override private public rec return seq sig static string struct then to true try type unit upcast use val void when while with "
                + "yield",
        },
        new CodeLanguage("Go", ".go")
        {
            Strings = [DoubleQuotes, Char, RawBackticks],
            Keywords = "any append bool break byte cap case chan close const continue copy default defer delete else error fallthrough false float32 float64 for func go "
                + "goto if import int int16 int32 int64 int8 interface iota len make map new nil package panic range recover return rune select string struct "
                + "switch true type uint uint16 uint32 uint64 uint8 uintptr var",
        },
        new CodeLanguage("GraphQL", ".graphql", ".gql")
        {
            LineComments = ["#"], BlockComments = [], Strings = [TripleQuotes, DoubleQuotes], HasAnnotations = true, Variable = '$',
            Keywords = "enum extend false fragment implements input interface mutation null on query scalar schema subscription true type union",
        },
        new CodeLanguage("Groovy", ".groovy", ".gradle", ".gvy", "Jenkinsfile")
        {
            Strings = [TripleQuotes, SingleTripleQuotes, DoubleQuotes, SingleQuotes], HasAnnotations = true,
            Keywords = "abstract as assert boolean break byte case catch char class const continue def default do double else enum extends false final finally float "
                + "for goto if implements import in instanceof int interface long native new null package private protected public return short static super "
                + "switch synchronized this throw throws trait transient true try var void volatile while",
        },
        Html,
        new IniLanguage(
            "INI", [".ini", ".cfg", ".inf", ".cnf", ".url", ".desktop", ".service", ".editorconfig", ".gitconfig", ".gitmodules", ".npmrc", ".pylintrc", ".sln.dotsettings"], ";#", "="),
        new CodeLanguage("Java", ".java", ".jav")
        {
            Strings = [TripleQuotes, DoubleQuotes, Char], HasAnnotations = true,
            Keywords = "abstract assert boolean break byte case catch char class const continue default do double else enum exports extends false final finally float "
                + "for goto if implements import instanceof int interface long module native new null opens package permits private protected public record "
                + "requires return sealed short static strictfp super switch synchronized this throw throws transient true try var void volatile when while yield",
        },
        JavaScript,
        new CodeLanguage(
            "JSON", ".json", ".jsonc", ".json5", ".jsonl", ".ndjson", ".geojson", ".topojson", ".webmanifest", ".har", ".ipynb", ".code-workspace", ".arb", ".map",
            ".prettierrc", ".eslintrc", ".babelrc", ".sarif", ".gltf")
        {
            QuotesNames = true, Keywords = "true false null",
        },
        new CodeLanguage("Kotlin", ".kt", ".kts")
        {
            Strings = [TripleQuotes with { Escape = '\0' }, DoubleQuotes, Char], NestsComments = true, HasAnnotations = true,
            Keywords = "abstract actual as break by catch class companion const constructor continue crossinline data do else enum expect external false final finally "
                + "for fun get if import in infix init inline inner interface internal is it lateinit noinline null object open operator out override package "
                + "private protected public reified return sealed set super suspend tailrec this throw true try typealias val value var vararg when where while",
        },
        new CssLanguage("Less", [".less"], true),
        new CodeLanguage("Lua", ".lua", ".rockspec")
        {
            LineComments = ["--"], BlockComments = [], RawStrings = RawStrings.Lua,
            Keywords = "and break do else elseif end false for function goto if in local nil not or repeat return self then true until while",
        },
        new CodeLanguage("Makefile", "Makefile", "GNUmakefile", ".mk", ".mak", ".make")
        {
            LineComments = ["#"], BlockComments = [], Strings = [], Variable = '$',
            Keywords = "define else endef endif export ifdef ifeq ifndef ifneq include override private sinclude undefine unexport vpath",
        },
        new MarkdownLanguage(),
        new CodeLanguage("Objective-C", ".m", ".mm")
        {
            Strings = [DoubleQuotes, SingleQuotes], HasDirectives = true, TextDirectives = ["error", "warning", "pragma"], HasAnnotations = true,
            Keywords = CKeywords + " BOOL id instancetype in nil Nil NO nonatomic nonnull nullable self SEL strong super weak YES",
        },
        new CodeLanguage("Pascal", ".pas", ".pp", ".dpr", ".dpk", ".lpr", ".inc")
        {
            BlockComments = [new("{", "}"), new("(*", "*)")], Strings = [DoubledSingleQuotes], IgnoresCase = true,
            Keywords = "and array as asm begin boolean break byte case cardinal char class const constructor continue destructor div do double downto else end except "
                + "exit exports false file final finalization finally for function goto if implementation in inherited initialization inline int64 integer "
                + "interface is label library longint mod nil not object of on operator or out overload override packed private procedure program property "
                + "protected public published raise read real record repeat resourcestring result set shl shr single string then threadvar to true try type unit "
                + "until uses var virtual while with word write xor",
        },
        Perl,
        new MarkupLanguage("PHP", [".php", ".phtml", ".php3", ".php4", ".php5", ".inc.php"], JavaScript, Css, Php),
        new CodeLanguage("PowerShell", ".ps1", ".psm1", ".psd1")
        {
            LineComments = ["#"], SeparatesComments = true, BlockComments = [new("<#", "#>")], NameSigns = "-", Variable = '$', Escape = '`', IgnoresCase = true,
            Strings = [new("@\"", "\"@") { HasOwnLines = true }, new("@'", "'@") { HasOwnLines = true },
                new("\"") { Escape = '`', IsMultiline = true, IsDoubled = true }, new("'") { Escape = '\0', IsMultiline = true, IsDoubled = true }],
            Keywords = "begin break catch class continue data define do dynamicparam else elseif end enum exit filter finally for foreach from function hidden if in "
                + "param process return static switch throw trap try until using while",
        },
        new IniLanguage("Properties", [".properties", ".env", ".conf"], "#!", "=:"),
        new CodeLanguage("Protocol Buffers", ".proto")
        {
            Keywords = "bool bytes double enum extend extensions false fixed32 fixed64 float import int32 int64 map message oneof option optional package public "
                + "repeated required reserved returns rpc service sfixed32 sfixed64 sint32 sint64 stream string syntax true uint32 uint64",
        },
        Python,
        new CodeLanguage("R", ".r", ".rprofile")
        {
            LineComments = ["#"], BlockComments = [], NameSigns = ".",
            Keywords = "break else FALSE for function if in Inf library NA NaN next NULL repeat require return TRUE while",
        },
        Ruby,
        new CodeLanguage("Rust", ".rs")
        {
            Strings = [OpenQuotes, Char], RawStrings = RawStrings.Rust, NestsComments = true,
            Keywords = "as async await bool box break char const continue crate dyn else enum extern f32 f64 false fn for i128 i16 i32 i64 i8 if impl in isize let "
                + "loop match mod move mut Option pub ref return Self self static str String struct super trait true type u128 u16 u32 u64 u8 union unsafe use "
                + "usize Vec where while",
        },
        new CodeLanguage("Scala", ".scala", ".sc", ".sbt")
        {
            Strings = [TripleQuotes with { Escape = '\0' }, DoubleQuotes, Char], NestsComments = true, HasAnnotations = true,
            Keywords = "abstract case catch class def do else enum export extends extension false final finally for given if implicit import inline lazy match new null "
                + "object open opaque override package private protected return sealed super then this throw trait transparent true try type using val var while "
                + "with yield",
        },
        new CssLanguage("SCSS", [".scss", ".sass", ".pcss"], true),
        Shell,
        new CodeLanguage("SQL", ".sql", ".ddl", ".dml", ".pls", ".plsql", ".psql", ".tsql", ".pks", ".pkb", ".prc", ".trg")
        {
            LineComments = ["--"], Strings = [DoubledSingleQuotes with { IsMultiline = true }, DoubledQuotes, new("`") { Escape = '\0' }], IgnoresCase = true, Keywords = SqlKeywords,
        },
        new CodeLanguage("Swift", ".swift")
        {
            Strings = [TripleQuotes, DoubleQuotes], NestsComments = true, HasDirectives = true, HasAnnotations = true,
            Keywords = "actor any as associatedtype async await Bool break case catch class continue convenience default defer deinit didSet do Double dynamic else enum "
                + "extension fallthrough false fileprivate final for func get guard if import in indirect init inout Int internal is lazy let mutating nil "
                + "nonisolated open operator optional override private protocol public repeat required rethrows return self Self set some static String struct "
                + "subscript super switch throw throws true try typealias unowned var weak where while willSet",
        },
        new CodeLanguage("Terraform", ".tf", ".tfvars", ".hcl")
        {
            LineComments = ["#", "//"], Strings = [DoubleQuotes], HereDocs = HereDocs.Shell,
            Keywords = "any bool data dynamic each else endfor endif false for for_each if in lifecycle list locals map module moved null number object output provider "
                + "provisioner resource self set string terraform true tuple variable",
        },
        new IniLanguage(
            "TOML", [".toml", "Cargo.lock", "poetry.lock", "Pipfile"], "#", "=",
            new CodeLanguage("TOML")
            {
                LineComments = ["#"], BlockComments = [], Keywords = "true false inf nan",
                Strings = [TripleQuotes, SingleTripleQuotes with { Escape = '\0' }, new("\""), new("'") { Escape = '\0' }],
            }),
        CreateJavaScript("TypeScript", ".ts", ".tsx", ".mts", ".cts"),
        new CodeLanguage("Visual Basic", ".vb", ".vbs", ".bas", ".cls", ".frm")
        {
            LineComments = ["'"], BlockComments = [], CommentWords = ["rem"], Strings = [DoubledQuotes], HasDirectives = true, IgnoresCase = true,
            Keywords = "AddHandler AddressOf Alias And AndAlso As Async Await Boolean ByRef Byte ByVal Call Case Catch CBool CByte CChar CDate CDbl CDec Char CInt Class "
                + "CLng CObj Const Continue CSByte CShort CSng CStr CType Date Decimal Declare Default Delegate Dim DirectCast Do Double Each Else ElseIf Empty "
                + "End EndIf Enum Erase Error Event Exit Explicit False Finally For Friend Function Get GetType Global GoTo Handles If Implements Imports In "
                + "Inherits Integer Interface Is IsNot Let Lib Like Long Loop Me Mod Module MustInherit MustOverride MyBase MyClass Namespace New Next Not Nothing "
                + "NotInheritable NotOverridable Object Of On Operator Option Optional Or OrElse Overloads Overridable Overrides ParamArray Partial Preserve "
                + "Private Property Protected Public RaiseEvent ReadOnly ReDim RemoveHandler Resume Return SByte Select Set Shadows Shared Short Single Static "
                + "Step Stop String Structure Sub SyncLock Then Throw To True Try TryCast TypeOf UInteger ULong UShort Using Variant Wend When While With "
                + "WithEvents WriteOnly Xor Yield",
        },
        Xml,
        new YamlLanguage(),
    ];

    private static readonly Dictionary<string, Language> ByEnding = All
        .SelectMany(language => language.Endings, (language, ending) => (ending, language))
        .ToDictionary(pair => pair.ending, pair => pair.language, StringComparer.OrdinalIgnoreCase);

    /// <summary>What programs add to the name of an older version of a file.</summary>
    private static readonly string[] CopyEndings = [".bak", ".old", ".orig", ".tmp", ".rej", "~"];

    /// <summary>Finds a language by the name of a file. Returns null if it is not known.</summary>
    public static Language? Find(string path)
    {
        var name = path.AsSpan(path.LastIndexOfAny(['/', '\\']) + 1);
        while (true)
        {
            // Whole names, and then from the longest ending to the shortest one.
            if (Get(name) is { } byName) return byName;
            for (int i = 1; i < name.Length; i++)
            {
                if (name[i] == '.' && Get(name[i..]) is { } byEnding) return byEnding;
            }

            int length = name.Length;
            foreach (string ending in CopyEndings)
            {
                if (name.Length > ending.Length && name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) name = name[..^ending.Length];
            }

            if (name.Length == length) return null;
        }

        static Language? Get(ReadOnlySpan<char> ending) => ByEnding.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ending, out var language) ? language : null;
    }

    /// <summary>What is in a short text, together with where each of its lines starts.</summary>
    /// <param name="path">Tells the language.</param>
    public static IEnumerable<(int LineStart, SyntaxToken Token)> GetTokens(string path, string text)
    {
        if (Find(path) is not { } language) yield break;
        var tokens = new TokenList();
        int state = 0, start = 0;
        foreach (string line in text.Split('\n'))
        {
            state = language.Scan(line, state, tokens);
            foreach (var token in tokens.Take()) yield return (start, token);
            start += line.Length + 1;
        }
    }

    /// <summary>Finds a language by the first line of a file.</summary>
    internal static Language? FindByStart(string line)
    {
        if (line.StartsWith("<?xml", StringComparison.Ordinal)) return Xml;
        if (line.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)) return Html;
        if (!line.StartsWith("#!", StringComparison.Ordinal)) return null;

        // Such as "#!/usr/bin/env python3".
        foreach (var (program, language) in ((string, Language)[])
            [("python", Python), ("perl", Perl), ("ruby", Ruby), ("node", JavaScript), ("php", ByEnding[".php"]), ("pwsh", ByEnding[".ps1"]), ("sh", Shell)])
        {
            if (line.Contains(program, StringComparison.Ordinal)) return language;
        }

        return null;
    }

    private static CodeLanguage CreateJavaScript(string name, params string[] endings) => new(name, endings)
    {
        Strings = [DoubleQuotes, SingleQuotes, new("`") { IsTemplate = true, IsMultiline = true }], NameSigns = "$", HasRegex = true, HasAnnotations = true,
        Keywords = JavaScriptKeywords,
    };
}
