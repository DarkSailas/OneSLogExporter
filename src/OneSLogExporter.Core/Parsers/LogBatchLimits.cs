namespace OneSLogExporter.Core.Parsers;

internal static class LogBatchLimits
{
    // Размер исходного текста оценивает объём данных пачки до сериализации.
    public const int MaxCharacters = 8 * 1024 * 1024;
}
