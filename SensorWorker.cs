using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TaskbarThermals;

internal sealed record SensorSample(string CpuName, string GpuName, Reading Reading);

internal sealed record SensorEnvelope
{
    public int Protocol { get; init; }
    public string? Kind { get; init; }
    public string? ProductVersion { get; init; }
    public SensorSample? Sample { get; init; }
    public string? Error { get; init; }
}

/// <summary>Private stdio endpoint. No hardware opens until the owned parent requests a sample.</summary>
internal static class SensorWorker
{
    internal const int Protocol = 1;
    internal static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    internal static int Run()
    {
        SensorReader? reader = null;
        try
        {
            return RunWithSampler(() =>
            {
                reader ??= new SensorReader();
                return new(reader.CpuName, reader.GpuName, reader.Read());
            });
        }
        finally { reader?.Dispose(); }
    }

    // The executable contracts exercise the real endpoint with controlled reads,
    // without loading a second hardware monitor or provoking a driver failure.
    internal static int RunWithSampler(Func<SensorSample> sample)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        return Serve(input, output, sample);
    }

    internal static int Serve(TextReader input, TextWriter output, Func<SensorSample> sample)
    {
        string? command;
        while ((command = input.ReadLine()) != null)
        {
            try
            {
                var response = command switch
                {
                    "hello" => new SensorEnvelope
                    {
                        Protocol = Protocol, Kind = "hello",
                        ProductVersion = typeof(SensorWorker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                    },
                    "sample" => new SensorEnvelope { Protocol = Protocol, Kind = "sample", Sample = sample() },
                    "stop" => null,
                    _ => throw new InvalidDataException("Unknown private sensor command."),
                };
                if (response is null) return 0;
                output.WriteLine(JsonSerializer.Serialize(response, Json));
                output.Flush();
            }
            catch (Exception ex)
            {
                output.WriteLine(JsonSerializer.Serialize(new SensorEnvelope { Protocol = Protocol, Kind = "error", Error = ex.Message }, Json));
                output.Flush();
                return 1;
            }
        }
        return 0;
    }
}
