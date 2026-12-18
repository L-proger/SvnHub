using System.Buffers.Binary;
using System.Text;
using Microsoft.AspNetCore.StaticFiles;

namespace SvnHub.Web.Support;

public static class RepositoryFileClassifier
{
    public const int SniffByteCount = 8192;

    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

    public static string GuessLanguage(string path)
    {
        var fileName = Path.GetFileName(path);
        var fileNameLanguage = GuessLanguageByFileName(fileName);
        if (fileNameLanguage is not null)
        {
            return fileNameLanguage;
        }

        var ext = Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(ext))
        {
            return "plaintext";
        }

        ext = ext.TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "md" => "markdown",
            "markdown" => "markdown",
            "mkd" => "markdown",
            "adoc" => "asciidoc",
            "asciidoc" => "asciidoc",
            "yml" => "yaml",
            "yaml" => "yaml",
            "json" => "json",
            "xml" => "xml",
            "csproj" => "xml",
            "props" => "xml",
            "targets" => "xml",
            "config" => "xml",
            "qrc" => "xml",
            "html" => "xml",
            "htm" => "xml",
            "css" => "css",
            "scss" => "scss",
            "less" => "less",
            "js" => "javascript",
            "mjs" => "javascript",
            "cjs" => "javascript",
            "ts" => "typescript",
            "cs" => "csharp",
            "csx" => "csharp",
            "c" => "c",
            "h" => "c",
            "cc" => "cpp",
            "cpp" => "cpp",
            "cxx" => "cpp",
            "hpp" => "cpp",
            "hh" => "cpp",
            "hxx" => "cpp",
            "s" => "armasm",
            "asm" => "armasm",
            "cmake" => "cmake",
            "mk" => "makefile",
            "mak" => "makefile",
            "dockerfile" => "dockerfile",
            "ini" => "ini",
            "cfg" => "ini",
            "conf" => "ini",
            "properties" => "properties",
            "ps1" => "powershell",
            "psm1" => "powershell",
            "psd1" => "powershell",
            "sh" => "bash",
            "bash" => "bash",
            "zsh" => "bash",
            "bat" => "dos",
            "cmd" => "dos",
            "java" => "java",
            "go" => "go",
            "rs" => "rust",
            "py" => "python",
            "rb" => "ruby",
            "php" => "php",
            "sql" => "sql",
            "gradle" => "gradle",
            "groovy" => "groovy",
            "kt" => "kotlin",
            "kts" => "kotlin",
            "swift" => "swift",
            "fs" => "fsharp",
            "fsx" => "fsharp",
            "vb" => "vbnet",
            "lua" => "lua",
            "pl" => "perl",
            "pm" => "perl",
            "r" => "r",
            "dart" => "dart",
            "scala" => "scala",
            "hs" => "haskell",
            "ex" => "elixir",
            "exs" => "elixir",
            "erl" => "erlang",
            "hrl" => "erlang",
            "v" => "verilog",
            "vh" => "verilog",
            "sv" => "verilog",
            "svh" => "verilog",
            _ => "plaintext",
        };
    }

    public static bool IsImagePath(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
    }

    public static bool IsPdfPath(string path) =>
        string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);

    public static bool IsHtmlPath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm";

    public static bool IsDxfPath(string path) =>
        string.Equals(Path.GetExtension(path), ".dxf", StringComparison.OrdinalIgnoreCase);

    public static bool IsSpreadsheetPath(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".xls" or ".xlsx" or ".xlsm" or ".xlsb";
    }

    public static bool IsInteractiveBomInputPath(string path) =>
        string.Equals(Path.GetFileName(path), "ibom-input.json", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).EndsWith(".ibom-input.json", StringComparison.OrdinalIgnoreCase);

    public static bool LooksPdfContent(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 5 &&
        bytes[0] == (byte)'%' &&
        bytes[1] == (byte)'P' &&
        bytes[2] == (byte)'D' &&
        bytes[3] == (byte)'F' &&
        bytes[4] == (byte)'-';

    public static string GetContentTypeOrDefault(string fileName)
    {
        if (ContentTypeProvider.TryGetContentType(fileName, out var contentType))
        {
            return contentType;
        }

        return "application/octet-stream";
    }

    public static RepositoryFileFormat Identify(string path, ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10])) return new("png", "image/png");
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff])) return new("jpeg", "image/jpeg");
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8)) return new("gif", "image/gif");
        if (prefix.StartsWith("RIFF"u8) && prefix.Length >= 12 && prefix[8..12].SequenceEqual("WEBP"u8)) return new("webp", "image/webp");
        if (prefix.Length >= 26 && prefix.StartsWith("BM"u8) && BinaryPrimitives.ReadInt32LittleEndian(prefix[14..]) is 12 or 40 or 52 or 56 or 108 or 124)
            return new("bmp", "image/bmp");
        if (LooksPdfContent(prefix)) return new("pdf", "application/pdf");
        if (prefix.StartsWith("MZ"u8) && prefix.Length >= 64)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(prefix[60..]);
            if (offset >= 64 && offset <= prefix.Length - 24 && prefix.Slice(offset, 4).SequenceEqual("PE\0\0"u8))
            {
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(prefix[(offset + 22)..]);
                return new((flags & 0x2000) != 0 ? "dll" : "pe", "application/vnd.microsoft.portable-executable");
            }
        }
        if (prefix.StartsWith("PK\u0003\u0004"u8) || prefix.StartsWith("PK\u0005\u0006"u8))
            return new("zip", "application/zip");

        var mime = GetContentTypeOrDefault(path);
        if (IsKnownBinarySearchPath(path) || LooksBinary(prefix))
            return new("unknown", "application/octet-stream");
        return new("text", NormalizeRawTextContentType(path, mime, prefix), IsText: true);
    }

    public static string NormalizeRawTextContentType(string fileName, string contentType, ReadOnlySpan<byte> bytes = default)
    {
        if (IsMarkdownFileName(fileName))
        {
            return "text/plain; charset=utf-8";
        }

        if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return contentType.Contains("charset=", StringComparison.OrdinalIgnoreCase)
                ? contentType
                : contentType + "; charset=utf-8";
        }

        if (LooksTextByFileName(fileName))
        {
            return "text/plain; charset=utf-8";
        }

        if (!bytes.IsEmpty && LooksTextContent(bytes))
        {
            return "text/plain; charset=utf-8";
        }

        return contentType;
    }

    public static bool LooksTextByFileName(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (IsKnownExtensionlessTextFile(fileName))
        {
            return true;
        }

        if (ContentTypeProvider.TryGetContentType(fileName, out var contentType))
        {
            if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/javascript", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/x-javascript", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(contentType, "application/x-sh", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is
            ".md" or ".markdown" or ".mkd" or ".rst" or ".adoc" or ".asciidoc" or
            ".txt" or ".log" or ".ini" or ".cfg" or ".conf" or ".config" or
            ".properties" or ".editorconfig" or
            ".yml" or ".yaml" or
            ".pro" or ".pri" or ".qrc" or
            ".cs" or ".csx" or ".csproj" or ".sln" or ".props" or ".targets" or
            ".json" or ".xml" or ".html" or ".htm" or ".css" or ".scss" or ".less" or
            ".js" or ".mjs" or ".cjs" or ".ts" or
            ".c" or ".h" or ".cc" or ".cpp" or ".cxx" or ".hpp" or ".hh" or ".hxx" or
            ".s" or ".asm" or
            ".cmake" or ".mk" or ".mak" or ".dockerfile" or
            ".v" or ".vh" or ".sv" or ".svh" or
            ".ps1" or ".psm1" or ".psd1" or ".sh" or ".bash" or ".zsh" or ".bat" or ".cmd" or
            ".java" or ".go" or ".rs" or ".py" or ".rb" or ".php" or ".sql" or
            ".gradle" or ".groovy" or ".kt" or ".kts" or ".swift" or ".fs" or ".fsx" or
            ".vb" or ".lua" or ".pl" or ".pm" or ".r" or ".dart" or ".scala" or ".hs" or
            ".ex" or ".exs" or ".erl" or ".hrl";
    }

    public static bool LooksTextContent(ReadOnlySpan<byte> bytes) => !LooksBinary(bytes);

    public static bool IsKnownBinarySearchPath(string path) =>
        IsImagePath(path) || IsPdfPath(path) || IsSpreadsheetPath(path) ||
        Path.GetExtension(path).ToLowerInvariant() is
            ".zip" or ".7z" or ".rar" or ".gz" or ".bz2" or ".xz" or ".tar" or
            ".exe" or ".dll" or ".so" or ".bin" or ".elf" or ".o" or ".a" or
            ".mp3" or ".mp4" or ".avi" or ".mov" or ".webm" or
            ".ods" or ".odt" or ".odp" or ".docx" or ".pptx" or ".sldprt" or ".sldasm";

    public static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var len = Math.Min(bytes.Length, SniffByteCount);
        if (len == 0)
        {
            return false;
        }

        // UTF-16 text commonly contains a zero byte in every code unit.
        if (bytes is [0xff, 0xfe, ..] or [0xfe, 0xff, ..])
        {
            var encoding = bytes[0] == 0xff ? Encoding.Unicode : Encoding.BigEndianUnicode;
            return encoding.GetString(bytes.Slice(2, (len - 2) & ~1)).Contains('\0');
        }
        var suspiciousControlBytes = 0;
        for (var i = 0; i < len; i++)
        {
            var b = bytes[i];
            if (b == 0)
            {
                return true;
            }

            if ((b < 0x20 && b is not (0x08 or 0x09 or 0x0A or 0x0C or 0x0D or 0x1B)) || b == 0x7F)
            {
                suspiciousControlBytes++;
            }
        }

        return suspiciousControlBytes > Math.Max(8, len / 20);
    }

    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }

            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public static string DecodeUtf8(byte[] bytes) => DecodeText(bytes);

    private static bool IsMarkdownFileName(string fileName) =>
        string.Equals(Path.GetExtension(fileName), ".md", StringComparison.OrdinalIgnoreCase);

    private static string? GuessLanguageByFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (string.Equals(fileName, "CMakeLists.txt", StringComparison.OrdinalIgnoreCase))
        {
            return "cmake";
        }

        if (string.Equals(fileName, "Dockerfile", StringComparison.OrdinalIgnoreCase))
        {
            return "dockerfile";
        }

        if (string.Equals(fileName, "Makefile", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "GNUmakefile", StringComparison.OrdinalIgnoreCase))
        {
            return "makefile";
        }

        if (string.Equals(fileName, ".editorconfig", StringComparison.OrdinalIgnoreCase))
        {
            return "ini";
        }

        return null;
    }

    private static bool IsKnownExtensionlessTextFile(string fileName) =>
        string.Equals(fileName, "README", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "LICENSE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "NOTICE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "CHANGELOG", StringComparison.OrdinalIgnoreCase) ||
        GuessLanguageByFileName(fileName) is not null;
}

public sealed record RepositoryFileFormat(string Format, string MimeType, bool IsText = false)
{
    public bool IsViewableImage => Format is "png" or "jpeg" or "gif" or "webp" or "bmp";
}
