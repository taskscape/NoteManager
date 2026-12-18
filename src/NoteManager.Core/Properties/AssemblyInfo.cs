using System.Runtime.CompilerServices;

// The app test suite needs the deterministic Markdown reader seam for transient-access recovery coverage.
[assembly: InternalsVisibleTo("NoteManager.App.Tests")]
[assembly: InternalsVisibleTo("NoteManager")]
[assembly: InternalsVisibleTo("NoteManager.Plugin.DocumentConversion")]
[assembly: InternalsVisibleTo("NoteManager.Plugin.GitIntegration")]
[assembly: InternalsVisibleTo("NoteManager.Plugin.Infostacker")]
