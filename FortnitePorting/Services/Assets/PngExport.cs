namespace FortnitePorting.Services;

/// <summary>Texture decode/encode settings for the API's PNG output (8-bit PNG, HDR textures tone-mapped too).</summary>
public static class PngExport
{
    public static readonly CUE4Parse_Conversion.Options.ExportOptions Options =
        new(textureFormat: CUE4Parse_Conversion.Options.ETextureFormat.Png, exportHdrTexturesAsHdr: false);
}
