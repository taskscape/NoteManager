using System.Diagnostics;
using NoteManager.Plugins;

namespace NoteManager.Plugin.DocumentConversion;

public sealed record Doc2MdProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool WasCancelled,
    bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !WasCancelled && !TimedOut;
}

public interface IDoc2MdProcessRunner
{
    Task<Doc2MdProcessResult> ConvertFileAsync(
        string inputPath,
        string outputPath,
        CancellationToken cancellationToken = default);
}

public sealed class Doc2MdProcessRunner(
    string executablePath,
    DocumentConversionOptions options) : IDoc2MdProcessRunner
{
    public async Task<Doc2MdProcessResult> ConvertFileAsync(
        string inputPath,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new Doc2MdProcessResult(-1, string.Empty, string.Empty, TimeSpan.Zero, true, false);
        }

        if (!File.Exists(executablePath))
        {
            return new Doc2MdProcessResult(
                -1,
                string.Empty,
                $"DOC2MD was not found at '{executablePath}'. Reinstall DOC2MD in its default location and restart NoteManager.",
                TimeSpan.Zero,
                false,
                false);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath)
                               ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in BuildArguments(inputPath, outputPath))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("DOC2MD.Cli did not start.");
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            stopwatch.Stop();
            return new Doc2MdProcessResult(
                -1,
                string.Empty,
                exception.Message,
                stopwatch.Elapsed,
                false,
                false);
        }

        var completion = await PluginProcessCompletion.WaitAsync(
            process,
            TimeSpan.FromMinutes(options.CommandTimeoutMinutes),
            cancellationToken);
        stopwatch.Stop();
        return new Doc2MdProcessResult(
            process.HasExited ? process.ExitCode : -1,
            completion.StandardOutput,
            completion.StandardError,
            stopwatch.Elapsed,
            completion.WasCancelled,
            completion.TimedOut);
    }

    internal IReadOnlyList<string> BuildArguments(
        string inputPath,
        string outputPath)
    {
        var arguments = new List<string>
        {
            "convert",
            "--input",
            inputPath,
            "--output",
            outputPath,
            "--json"
        };
        arguments.Add("--pdf-processing");
        arguments.Add(options.PdfProcessing);
        if (options.PdfProcessing.Equals("local", StringComparison.Ordinal))
        {
            arguments.Add("--ocr-languages");
            arguments.Add(options.OcrLanguages);
        }

        return arguments;
    }
}
