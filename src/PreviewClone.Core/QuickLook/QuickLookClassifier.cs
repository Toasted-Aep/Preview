namespace PreviewClone.Core.QuickLook;

/// <summary>The viewer a file gets.</summary>
public enum QuickLookKind
{
    /// <summary>No viewer: the card with icon, size and date, or the preview of another program.</summary>
    Unknown,

    /// <summary>A PDF document.</summary>
    Pdf,

    /// <summary>A picture.</summary>
    Image,

    /// <summary>A 3D scene.</summary>
    Scene3D,

    /// <summary>A video.</summary>
    Video,

    /// <summary>A sound file.</summary>
    Audio,

    /// <summary>Markdown.</summary>
    Markdown,

    /// <summary>A workbook or a table.</summary>
    Spreadsheet,

    /// <summary>A text document (Word, RTF).</summary>
    Document,

    /// <summary>A presentation.</summary>
    Slides,

    /// <summary>A font.</summary>
    Font,

    /// <summary>Text, source code and data.</summary>
    Code,

    /// <summary>A web page or an SVG drawing.</summary>
    Web,

    /// <summary>An archive.</summary>
    Archive,

    /// <summary>A folder.</summary>
    Folder,
}

/// <summary>The buttons at the right of the title bar.</summary>
[Flags]
public enum QuickLookButtons
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Rotate left, or right with Alt.</summary>
    Rotate = 1,

    /// <summary>Markup.</summary>
    Markup = 2,

    /// <summary>Trim.</summary>
    Trim = 4,

    /// <summary>Rendered or raw.</summary>
    Source = 8,

    /// <summary>Share.</summary>
    Share = 16,

    /// <summary>Open with Preview.</summary>
    OpenWithPreview = 32,

    /// <summary>Open with the default program.</summary>
    OpenWithDefault = 64,
}

/// <summary>Chooses the viewer and the buttons of a file.</summary>
public static class QuickLookClassifier
{
    private static readonly Dictionary<string, QuickLookKind> s_kinds = Build();

    /// <summary>Returns the viewer of a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="isFolder">Whether it is a folder.</param>
    /// <returns>The kind.</returns>
    public static QuickLookKind Classify(string path, bool isFolder = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (isFolder)
        {
            return QuickLookKind.Folder;
        }

        var extension = Path.GetExtension(path);
        if (s_kinds.TryGetValue(extension, out var kind))
        {
            return kind;
        }

        // Files whose whole name says what they are.
        return Path.GetFileName(path).ToUpperInvariant() is "README" or "LICENSE" or "LICENCE" or "MAKEFILE" or "DOCKERFILE" or ".GITIGNORE" or ".GITATTRIBUTES" or ".EDITORCONFIG"
            ? QuickLookKind.Code
            : QuickLookKind.Unknown;
    }

    /// <summary>Returns the buttons of a kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The buttons.</returns>
    public static QuickLookButtons GetButtons(QuickLookKind kind) => kind switch
    {
        QuickLookKind.Image => QuickLookButtons.Rotate | QuickLookButtons.Markup | QuickLookButtons.Share | QuickLookButtons.OpenWithPreview,
        QuickLookKind.Pdf => QuickLookButtons.Markup | QuickLookButtons.Share | QuickLookButtons.OpenWithPreview,
        QuickLookKind.Scene3D => QuickLookButtons.Share | QuickLookButtons.OpenWithPreview,
        QuickLookKind.Video => QuickLookButtons.Trim | QuickLookButtons.Rotate | QuickLookButtons.Share | QuickLookButtons.OpenWithDefault,
        QuickLookKind.Audio => QuickLookButtons.Trim | QuickLookButtons.Share | QuickLookButtons.OpenWithDefault,
        QuickLookKind.Markdown => QuickLookButtons.Source | QuickLookButtons.Share | QuickLookButtons.OpenWithDefault,
        _ => QuickLookButtons.Share | QuickLookButtons.OpenWithDefault,
    };

    private static Dictionary<string, QuickLookKind> Build()
    {
        var kinds = new Dictionary<string, QuickLookKind>(StringComparer.OrdinalIgnoreCase);
        Add(QuickLookKind.Pdf, ".pdf");
        Add(QuickLookKind.Image, ".jpg .jpeg .jpe .jfif .png .tiff .tif .heic .heif .hif .avif .webp .jp2 .j2k .j2c .jpf .jpx .exr .gif .ico .cur .bmp .dib .psd .tga .icb .vda .vst .hdr .rgbe .jxr .wdp .hdp .dds .dng .cr2 .cr3 .crw .nef .nrw .arw .srf .sr2 .orf .rw2 .raf .pef .srw .raw .rwl .3fr .erf .kdc .dcr .mrw .mos .x3f .iiq");
        Add(QuickLookKind.Scene3D, ".usd .usda .usdc .usdz .ply .stl .vdb .gltf .glb");
        Add(QuickLookKind.Video, ".mp4 .m4v .mov .mkv .webm .avi .wmv .3gp .3g2 .mts .m2ts .mpg .mpeg");
        Add(QuickLookKind.Audio, ".mp3 .m4a .wav .flac .aac .ogg .oga .opus .aiff .aif .aifc .wma .m4b");
        Add(QuickLookKind.Markdown, ".md .markdown .mdown .mkd");
        Add(QuickLookKind.Spreadsheet, ".xlsx .xlsm .csv .tsv");
        Add(QuickLookKind.Document, ".docx .docm .rtf");
        Add(QuickLookKind.Slides, ".pptx .pptm");
        Add(QuickLookKind.Font, ".ttf .otf .ttc .otc .woff .woff2");
        Add(QuickLookKind.Web, ".html .htm .xhtml .svg");
        Add(QuickLookKind.Archive, ".zip .cbz .nupkg .jar .tar .tgz .gz");
        Add(QuickLookKind.Code, ".txt .text .log .json .jsonc .json5 .xml .xaml .xsd .xsl .xslt .config .props .targets .csproj .vbproj .fsproj .vcxproj .sln .slnx .cs .csx .vb .fs .fsx .c .h .cc .cpp .cxx .hpp .hxx .hlsl .hlsli .glsl .vert .frag .m .mm .swift .java .kt .kts .scala .go .rs .py .pyw .rb .php .pl .lua .r .jl .dart .js .mjs .cjs .jsx .ts .tsx .vue .css .scss .less .sql .sh .bash .zsh .ps1 .psm1 .psd1 .bat .cmd .yml .yaml .toml .ini .cfg .conf .env .properties .gradle .cmake .mak .mk .tex .bib .srt .vtt .reg .inf .diff .patch .proto .graphql .tf .rst .adoc");
        return kinds;

        void Add(QuickLookKind kind, string extensions)
        {
            foreach (var extension in extensions.Split(' '))
            {
                kinds.Add(extension, kind);
            }
        }
    }
}
