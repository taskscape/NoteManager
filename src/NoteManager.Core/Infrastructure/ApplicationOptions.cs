using System.Text.RegularExpressions;

namespace NoteManager.App.Infrastructure;

public sealed record ApplicationOptions(
    string? FolderPath,
    string? AutomationPipeName,
    Uri? InfostackerBaseUri)
{
    private static readonly Regex PipeNamePattern =
        new(@"\A[A-Za-z0-9._-]{1,32}\z", RegexOptions.CultureInvariant);

    public const string Usage =
        "Usage: NoteManager [--folder <path>] [--automation-pipe <name>] [--infostacker-base-url <url>]";

    public static ApplicationOptions Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string? folderPath = null;
        string? automationPipeName = null;
        Uri? infostackerBaseUri = null;

        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var separator = argument.IndexOf('=');
            var option = separator < 0 ? argument : argument[..separator];
            if (option is not ("--folder" or "-f" or "--automation-pipe" or "--infostacker-base-url"))
            {
                throw new ArgumentException($"Unknown option '{option}'.");
            }

            var value = separator >= 0 ? argument[(separator + 1)..]
                : index + 1 < arguments.Count && !arguments[index + 1].StartsWith('-')
                    ? arguments[++index]
                    : string.Empty;
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"Option '{option}' requires a value. Use {option}=VALUE if the value starts with a dash.");
            }

            switch (option)
            {
                case "--folder" or "-f":
                    try
                    {
                        folderPath = Path.GetFullPath(value);
                    }
                    catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
                    {
                        throw new ArgumentException("The startup folder path is invalid.", exception);
                    }
                    break;

                case "--automation-pipe":
                    if (!PipeNamePattern.IsMatch(value))
                    {
                        throw new ArgumentException(
                            "The automation pipe name must be 1–32 characters and may contain only letters, numbers, dots, underscores, and hyphens.");
                    }

                    automationPipeName = value;
                    break;

                case "--infostacker-base-url":
                    if (!Uri.TryCreate(
                            value,
                            UriKind.Absolute,
                            out var candidateBaseUri)
                        || candidateBaseUri.Scheme is not ("http" or "https"))
                    {
                        throw new ArgumentException(
                            "The Infostacker base URL must be an absolute HTTP or HTTPS URL.");
                    }

                    infostackerBaseUri = candidateBaseUri;
                    break;
            }
        }

        return new ApplicationOptions(
            folderPath,
            automationPipeName,
            infostackerBaseUri);
    }
}
