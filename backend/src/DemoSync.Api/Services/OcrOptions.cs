namespace DemoSync.Api.Services;

public sealed class OcrOptions
{
    public string TesseractPath { get; set; } = "tesseract";

    public string Language { get; set; } = "eng";

    public int PageSegmentationMode { get; set; } = 6;

    /// <summary>Words with a Tesseract confidence (0-100) below this value are discarded.</summary>
    public double MinWordConfidence { get; set; } = 30;

    public int ProcessTimeoutSeconds { get; set; } = 30;

    public bool Enabled { get; set; } = true;
}

