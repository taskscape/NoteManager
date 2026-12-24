# Avalonia desktop UI tests

This Windows-only NUnit/FlaUI suite launches the current Avalonia
`NoteManager.Desktop` executable and operates its controls through UI Automation.

Run it from an unlocked interactive Windows session:

```powershell
.\tests\Run-UiTests.ps1 -Configuration Debug
```

The suite verifies:

- a large-vault index build disables search with an indexing message until ready;
- physical typing followed by Enter, zero results, and the visible empty state;
- strict implicit `AND`, newest-modified ordering, phrases, field operators,
  literal slash matching, and exclusions;
- best-match implicit `OR`, relevance ordering, `+`, `-`, and `*`;
- search-owned sorting, invalid-expression retention, and clearing search;
- composition of tag navigation and full-text search;
- recovery of a pending query after a missing or corrupt search index;
- physical note-title renaming behavior
- draft recovery, shutdown after a failed save, conflict resolution and safe deletion
- creating a note under active filters, tag assignment, attachment import, and editor and row drops
- Tools → Plugins discovery and vault-local Git Integration activation
- PDF import, local Document Conversion and preservation of edited notes during rescans
- Infostacker publishing, retries, conflict handling and attachment privacy
- packaged application behavior with a missing or invalid Infostacker plugin

Each scenario creates a disposable vault and waits for the real background
index to report **Full-text ready**. Failures write a screenshot, UI Automation
tree, and TRX results below `artifacts\ui-tests`.

The project is intentionally separate from the cross-platform solution because
FlaUI/UIA3 requires Windows and an interactive desktop session. The portable
parser, service, and view-model tests remain in `NoteManager.App.Tests`.

## Note safety

Run the seven note safety scenarios separately with

```powershell
.\tests\Run-UiTests.ps1 -Configuration Release -Filter "FullyQualifiedName~NoteSafetyUiTests"
```

The 11 cases cover recovery with and without an external edit, a locked file
during shutdown, another edit during overwrite confirmation, and both choices
after an external deletion. They also check deletion and search for same-named
notes in different folders and the four confirmation dialogs, including Cancel.

The two crash tests wait for the full draft to reach its checkpoint, then
terminate only the NoteManager process they launched. They reopen the same
temporary vault and check the editor and saved Markdown.

## Everyday note management

Run the note management scenarios from an unlocked Windows desktop with the WebView2
runtime available for PDF previews.

```powershell
.\tests\Run-UiTests.ps1 -Configuration Release -Filter "FullyQualifiedName~NoteManagementUiTests"
```

The cases exercise the note context menu, Ctrl+N during a filtered search,
the Assign tags dialog, the file picker, and drag and drop.

### Drag and drop

Run just the four drag-and-drop scenarios with

```powershell
.\tests\Run-UiTests.ps1 -Filter "Category=AttachmentDrop"
```

Leave the mouse and keyboard free. The tests drag files from a temporary
**Test files** window into the running application. They generate image and
Office samples locally and use the repository's sample PDF. No Office
installation is required.

- Drop PDF, JPG, JPEG, PNG, GIF, DOC, DOCX, XLS, XLSX, PPT, and PPTX files
  together into a nested note. Verify the copied bytes, mid-paragraph caret
  insertion, and inline previews in drop order. Delete the original samples
  and reopen the app to check the previews again.
- Drop two files named `file.png`, including one already beside the note,
  along with an unsupported file. Verify `file 1.png` and `file 2.png`,
  both originals, and the unsaved draft around the embeds.
- Drop a vault GIF into a folder with two occupied names. Check that the
  existing files survive and the next numbered copy renders after restart.
- Drop onto an unselected note row. Verify that only that note receives
  the embeds and the current draft is saved.

## Search recovery and document conversion

Run scenarios 19–20 on an unlocked Windows desktop with

```powershell
.\tests\Run-UiTests.ps1 -Configuration Release -Filter "FullyQualifiedName~UnavailableIndexRestoresBrowsing|FullyQualifiedName~DocumentConversionUiTests"
```

The two recovery cases remove or corrupt the temporary vault's search database
after a successful query. They verify that browsing replaces stale results and
**Rebuild index** reruns the pending query without further input.

The conversion case requires `%ProgramFiles%\Taskscape\DOC2MD\DOC2MD.Cli.exe`
and is skipped if it is absent. The automation channel opens the Plugins
dialog and the same native picker as **File → Import PDF documents**.
The test enables the plugin and selects the file through Windows UI Automation.
The test checks the PDF copy, extracted text, source marker, embed and search
results. It edits the generated note and restarts with a second PDF to confirm
that a new scan completes without rewriting the edited Markdown.

## Infostacker sharing

Place the InfostackerService checkout beside NoteManager or set
`NOTEMANAGER_INFOSTACKER_SERVICE` to the directory containing `Infostacker.csproj`.
Use a service revision that implements `POST /sharing/publish`, idempotency
keys, note fingerprints and conditional updates. The older upload-only
controller returns HTTP 405 for these tests. The compatible service revision
`72104f3` includes the required protocol.
Run the scenario from the NoteManager root with an unlocked Windows desktop.

```powershell
.\tests\Run-UiTests.ps1 -Configuration Release -Filter "FullyQualifiedName~InfostackerSharingUiTests"
```

The test builds the local service, starts it on a temporary loopback port and
uses the bundled plugin to publish a note with a PDF and an image. It restarts
NoteManager, edits the note, replaces the image and updates the same link.

The test covers reactivation in the same session, after restarting NoteManager
and after switching vaults. On returning to a disabled vault or restarting,
the plugin must remain unchecked and Share must stay hidden. After reactivation,
the dialog must show the original link and update that same publication.

The two-vault cases publish `03 Invoice.md` in both vaults. The notes have
different text and same-named attachments with different bytes. Sharing stays
enabled in the second vault while disabled in the first. Each note must get
its own public link. The restart cases cover both vaults enabled and only the
second vault enabled. In the latter case, the test checks the plugin checkbox
and Share visibility in both vaults before re-enabling the first. It verifies
each original link in the Share dialog before editing either note.

Each two-vault case updates both notes in turn and checks that the service keeps
exactly the two original IDs. An independent HTTP client checks that the other
page, version tag, attachment URLs and file contents stay unchanged.

The desktop's publish buttons copy the loopback link to the system clipboard.

### Sharing reliability and packaging

Run the eight cases covering scenarios 8–14 with the following filter.

```powershell
.\tests\Run-UiTests.ps1 -Configuration Release -Filter "FullyQualifiedName~InfostackerReliabilityUiTests|FullyQualifiedName~InfostackerPackageUiTests"
```

The six publishing cases use temporary vaults and the local service described
above. Two independent NoteManager processes edit one publication to test
stale updates and explicit review. For a lost response, a loopback relay
discards the first successful reply after reading the real publication ID.
After restart the test checks that the retry uses the same key and ID.

The remaining publishing cases check attachment selection and removal,
replacement with same-sized bytes, a missing required PDF, and a private
link marker copied to a renamed note in another vault. They check the
public page, downloaded files and service storage alongside the Share dialog.

The two packaging cases publish a self-contained Windows x64 app to a
temporary folder. Each removes or corrupts only that copy's Infostacker
DLL, checks editing and both sharing controls, then restores the DLL and
restarts the app. These cases do not require the service checkout.
