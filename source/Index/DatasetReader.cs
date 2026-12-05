using System.IO.Compression;

namespace Shoko.Plugin.Imdb.Index;

internal sealed class DatasetReader : IDisposable
{
    private readonly StreamReader _reader;
    private readonly string _path;
    private readonly int _columns;
    private int _line = 1;

    public DatasetReader(string path, string[] headers)
    {
        _path = path;
        var stream = File.OpenRead(path);
        try
        {
            _reader = new StreamReader(new GZipStream(stream, CompressionMode.Decompress));
            var actual = _reader.ReadLine()?.Split('\t');
            if (actual is null || !actual.SequenceEqual(headers))
                throw new InvalidDataException($"Unexpected dataset header in {path}.");
            _columns = headers.Length;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public async ValueTask<string[]?> ReadAsync(CancellationToken cancellationToken)
    {
        var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (line is null)
            return null;
        _line++;
        var columns = line.Split('\t');
        if (columns.Length != _columns)
            throw new InvalidDataException($"Invalid column count in {_path}, line {_line}.");
        return columns;
    }

    public void Dispose() => _reader.Dispose();
}
