namespace Badlook.Core.Mail;

/// <summary>Signature filter before native decoding. Dimensions and decode success are checked separately.</summary>
public static class RasterImage
{
    public static string? MediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10])) return "image/png";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[255, 216, 255])) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }
}
