namespace OneSLogExporter.Core.Parsers;

public static class LogFileReader
{
    public static bool IsSharingViolation(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

    public static async ValueTask<FileStream> OpenAsync(string path, int bufferSize, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
            }
            catch (IOException error) when (IsSharingViolation(error) && attempt < 2)
            {
                await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }
}
