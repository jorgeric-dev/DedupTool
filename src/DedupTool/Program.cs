using System.Text.Json;
using DedupTool;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("usage: DedupTool <batch.json> <loadfile.csv>");
            return 2;
        }

        var batchJsonPath = args[0];
        var loadFileCsvPath = args[1];

        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        Batch batch;
        DedupResult dedupResult;
        try
        {
            // Stream from disk rather than ReadAllText: avoids holding the raw JSON
            // string and the object graph at the same time on large batches (SPEC §6.2).
            using (var batchFileStream = File.OpenRead(batchJsonPath))
            {
                batch = JsonSerializer.Deserialize<Batch>(batchFileStream, jsonOptions)
                        ?? throw new InvalidDataException("Batch file was empty.");
            }
            dedupResult = Deduper.Run(batch);
        }
        catch (Exception inputError) when (inputError is InvalidDataException or JsonException or IOException)
        {
            Console.Error.WriteLine($"error: {inputError.Message}");
            return 1;
        }
        LoadFileWriter.Write(loadFileCsvPath, dedupResult.Rows);

        Console.WriteLine($"{batch.BatchId}: {batch.Documents.Count} documents in, {dedupResult.Rows.Count} out, {dedupResult.Suppressed} suppressed as duplicates.");
        return 0;
    }
}
