# Plan: projects scroll, pending-changes order, keep edits over a new version, version number, bug list

Written 2026-12-01 (1405/09/10). Status: **items 1–4 and 6 implemented (uncommitted); part B planned** (B6 in `ChangesVm`, B10, B11 and B14 are fixed by item 3).

Every change lands in both front ends (`JsonInsight/` WPF and `WebJsonInsight/` Photino) in the same
pass, with tests, and the README sections named below are rewritten with it.

## Resume here

| # | Item | Size | Status |
|---|---|---|---|
| 1 | Projects screen does not scroll (Photino) | small | **done 2026-12-01, uncommitted**; not yet looked at in a running window |
| 2 | Pending changes: tier order and selected tier | small | **done 2026-12-01, uncommitted**; 2 tests added in `LiveDocumentTests` |
| 3 | Keep unsaved edits when the source has a newer version (rebase) | large | **done 2026-12-01, uncommitted**; not yet tried against a real Vault. Fixes B6 (ChangesVm half), B10, B11, B14 with it |
| 4 | Version becomes `vMAJOR.MINOR.COMMITS` | small | **done 2026-12-01, uncommitted**; build stamps 1.0.25 |
| 5 | Bug list from the repo review (part B) | per bug | planned |
| 6 | Unticked source hidden everywhere (only ticked sources are read; Load needs the tick) | small | **done 2026-12-01, uncommitted**; `SourceCatalog.Build`, README updated |

Suggested order: 1, 2, 4 (independent, small) → the P0 bugs of part B → 3 → the rest of part B.
B6, B10, B11 and B14 touch the same code as item 3 and are done inside it.

Decisions taken with the user on 2026-12-01:

- Item 2: the list is always in Sources order; the current tier is only pre-selected.
- Item 3: on a conflict, ask per key (mine or theirs). The same mechanism runs on Pull, on the
  Sources tab's Load and in the Pending changes window.
- Item 4: the last number is the git commit count, so it goes up per commit, not per local rebuild.

---

## Part A — the four requested changes

### 1. Projects screen does not scroll

**Cause.** `WebJsonInsight/wwwroot/css/app.css:361` `.projects` has no `overflow`, its parent
`.app-content` (`:173`) has none either, and `html, body` are `overflow: hidden` (`:19`). Rows below
the window edge are cut off. This is the Photino app on every OS, not only macOS; the WPF screen has
a `ScrollViewer` (`JsonInsight/Views/ProjectsView.xaml:15`).

**Change** (CSS only, same behaviour as WPF: the whole screen scrolls):

```css
.projects { flex: 1; min-height: 0; overflow: auto; }
.projects > .card { flex: none; }
```

The second rule is required: `.card-flush` is `overflow: hidden`, so as a flex child of a
height-limited column it would shrink and clip its rows instead of letting `.projects` scroll.

**Test.** A `RenderTests` check cannot see layout, so: add a hygiene test that the `.projects` rule
carries `overflow`, and check by hand with 15+ projects in a 700px-high window on macOS and Windows.

### 2. Pending changes: tier order and selected tier

**Cause.** `DocumentStore.ModifiedTiers` (`JsonInsight.Core/Editing/DocumentStore.cs:65`) returns
tiers in the order their editors were first opened, and `ChangesVm` (`ChangesVm.cs:157-166`, and
`Refresh` at `:383`) uses that order and selects the first.

**Change** (`JsonInsight.Presentation/ViewModels/ChangesVm.cs` only; both dialogs bind `Vm.Tiers`):

1. Build `Tiers` from `main.Documents.Where(d => main.Store.IsModified(d.Id))`. `Documents` is
   already in Sources order (`MainVm.AdoptDocument` sorts by the catalog).
2. Select `main.JsonEditor?.Tier` (the tier picked on the Tier editor tab) if it is in the list,
   otherwise the first.
3. `Refresh()` uses the same ordering. After a push, move to the next tier after the pushed one in
   that order (wrapping), not back to the first.

**Tests.** In `LiveDocumentTests` / `WritePathTests`: edit prod then dev → list is dev, prod; Tier
editor on prod → prod selected; Tier editor on an unmodified tier → first selected; after pushing
dev → prod selected.

### 3. Keep unsaved edits when the source has a newer version

**Today.** Three places throw edits away when a tier is read again:

| Where | Code | What happens |
|---|---|---|
| Push, source moved | `PushPlan.Stale`, `JsonInsight.Core/Vault/VaultPusher.cs:79` | push refused: "pull again and redo the change" |
| Pull from Vault | `MainVm.cs:692-695` (`Store.Drop` per document), after a second-press warning in `TiersVm.cs:377` | all edits dropped |
| Sources → Load, and the read-back after a push | `MainVm.AdoptDocument`, `MainVm.cs:1017` | that tier's edits dropped, no warning |

The README states this is deliberate ("This app cannot merge two documents and must not pretend
to"). This item reverses that, key by key.

**Design: a three-way rebase per tier.**

- *base* = `DocumentEditor.Original` (the document as read at v34)
- *mine* = `DocumentEditor.Working` (base + my edits)
- *theirs* = the freshly read document (v36)

New class `JsonInsight.Core/Editing/DocumentRebaser.cs`:

1. List my changes as the topmost Added / Edited / Removed paths of base → mine. Reuse the walk in
   `DocumentEditor.Compare` (`DocumentEditor.cs:491`) by making it a static two-tree function; an
   added or removed section is one unit at its own path, not one per key inside it.
2. For each unit at path P, compare base@P with theirs@P (canonical text; "absent" and JSON `null`
   are different states, see bug B4):
   - theirs did not touch P → apply mine onto theirs. **Kept.**
   - theirs@P equals mine@P → nothing to do. **Already there.**
   - anything else, including theirs removing an ancestor of P → **conflict**.
3. Arrays: element paths are positional (`X[3]`). If the array's length differs between base and
   theirs, the whole array is one unit (conflict if I changed anything inside it). An all-scalar
   array is always one unit, as it is today.
4. Result: the merged tree (theirs + kept changes, conflicts left at **theirs**), and three lists:
   kept, already there, conflicts (path, base, mine, theirs).

`DocumentStore.Rebase(TierDocument fresh)` replaces `Drop` at the three places above: it builds a
new `DocumentEditor` over `fresh`, sets its working tree to the merged tree and stores the tier's
open conflicts. Undo history does not survive a rebase (it describes trees that no longer exist);
the rebase is the first step of the new history.

**Conflicts** are resolved in the Pending changes window, per key:

- A new section above "Queued changes": one row per conflict with base, mine and theirs
  (secrets through `SecretMasker.Describe`, as everywhere else) and two buttons, **Keep mine** and
  **Keep theirs**. Keep mine applies my value as a normal edit; Keep theirs only closes the row.
- `PushVm.CanPush` is false while the selected tier has an open conflict, and says so.
- The title bar's unsaved hint and the status line name the tiers with open conflicts, so a Pull
  that produced some is not silent.

**Where it runs.**

- **Pending changes, source moved:** the refusal text changes to name the way out, and a button
  **Update to v36 and keep my changes** reads the tier, rebases, and re-checks. The fences stay as
  they are: `PushPlan.Stale` still refuses a plan whose base is not live, and the check-and-set
  still protects the gap between check and write.
- **Pull from Vault** and **Sources → Load:** rebase instead of drop. The "press Pull again to
  discard" second press goes away for these two (nothing is discarded any more); its bug B14 goes
  with it.
- **Still discards, still asks first:** Sources → Apply when a row was repointed to a different
  secret or file (`MainVm.cs:845`). Those edits were made against another source; rebasing them
  would copy one environment's values into another.
- A tier that comes back UNAVAILABLE keeps its old document and its edits (fixes B11).
- Local-file sources use the same path; *theirs* is the file as it is on disk now.

**Status text** after each rebase, also in the Logs tab:
`dev updated v34 → v36: 5 changes kept, 1 already in v36, 2 need a choice in Pending changes.`

**Steps.**

1. Core: static tree diff, `DocumentRebaser`, `DocumentStore.Rebase` + conflict store. Unit tests:
   scalar kept / same / conflict; my add vs their add; my remove vs their edit inside it; their
   removal of a parent; array same length and changed length; `null` values; nothing left to push
   after the rebase (tier leaves the modified list).
2. Presentation: `MainVm` pull / `AdoptDocument` call `Rebase`; `ChangesVm` conflict rows and the
   Update button; `PushVm` gate; `TiersVm` second-press removal. Tests beside `PushTests`,
   `LiveDocumentTests`, `WritePathTests`.
3. Views: conflict section and button in `ChangesDialog.xaml` and `ChangesDialog.razor`.
4. Do B6, B10, B11 and B14 here (same code).
5. README: rewrite *Safety*, *Pushing to Vault*, *A pull leaves you where you were*, and the
   `PushPlan.Stale` / `DocumentStore.Drop` doc comments.

### 4. Version becomes `vMAJOR.MINOR.COMMITS`

**Today.** `Directory.Build.props` uses MinVer: no `v*` tag exists, so every build is
`1.0.0-alpha.0.<commits>`. `AppVersion.cs` shows that in the header.

**Change.**

1. `Directory.Build.props`: remove the MinVer package and its two properties. Add
   `<VersionMajorMinor>1.0</VersionMajorMinor>` and a target that runs before version generation:
   `git rev-list --count HEAD` → `Version`, `FileVersion`, `InformationalVersion` =
   `$(VersionMajorMinor).<count>`; `AssemblyVersion` = `$(VersionMajorMinor).0.0`. When git or the
   `.git` folder is missing (a source zip), the count is `0`. Set
   `IncludeSourceRevisionInInformationalVersion` to false so no `+hash` is appended.
2. `JsonInsight.Presentation/Platform/AppVersion.cs`: update the comments and the tooltip
   ("build N of the 1.0 line"); the `+metadata` trim can stay.
3. A release is made by raising `VersionMajorMinor` by hand; the count keeps running and is not
   reset. A shallow clone would give a low count, so any future CI needs a full fetch.
4. README: the version paragraph, if one mentions MinVer or tags.

Today the header would read `v1.0.25`. Rebuilding without committing keeps the number.

---

## Part B — bugs found in the repo review

Three read-only passes on 2026-12-01 (Core, view models, both front ends). **B1 and the causes of
items 1–3 were re-checked by hand; the rest are as the reviewers reported them** ("confirmed" =
the code path was read end to end or run in a scratch probe, "plausible" = needs a run to see).
Check each one again before fixing it.

Also seen while running the tests: `RepositoryHygieneTests.No_file_names_the_deployment_this_tool_was_built_for`
fails at HEAD (README.md line 27 and four `Samples/prod.*.json` files name the deployment). Not
caused by this work; either the files or the test's allow-list needs deciding.

**Fixed 2026-12-01 (second pass):** B1 startup crash, B4 `RevertNode` on null, B5 key names
escaped in paths (`ConfigPath.Escape` / `Child`, `JsonNavigator.KeyOf`), B7 local-file re-check
before the write, B8 + B9 settings (unreadable file never saved over, atomic writes,
case-insensitive dictionaries after load), B12 prompt on close in both windows.
**Dismissed by the user:** B2 and B3 (secrets shown in the Pending changes list and in Compare files).

### P0 — crash, wrong data pushed, secrets shown or lost

| # | Where | Problem | Fix |
|---|---|---|---|
| B1 | `MainVm.cs:285` → `:323` | With **Always open the last project** ticked, the constructor calls `OpenProject` before `InitializeEngine`; `Store.Clear()` runs on a null `Store`. The app throws at startup, and in Photino the box cannot be unticked. Confirmed by hand. | Call `InitializeEngine()` first. Add a test that constructs `MainVm` with the box on. |
| B2 | `ChangesVm.cs:286-298`, `:323` | The Pending changes list prints secrets in clear: an added/removed section or a whole-array edit gets a row holding the full subtree JSON, classified by the container path, so not masked. Confirmed. | Container rows show a key count; classify leaves from the original flatten with the real value. |
| B3 | `DiffEntry.cs:120-129` | Compare files prints the members of a secret-classified array in the row detail. Confirmed by reading. | For `Secret`, print counts or fingerprints. |
| B4 | `DocumentEditor.cs:338-359` | `RevertNode` treats "original value is `null`" as "was absent" and deletes the key; the next push removes it. Restore on a removed null key restores nothing. Confirmed (probe). | Branch on `Holds(Original, path)`. |
| B5 | `Flattener.cs:259`, `EditApplier.cs:67`, `JsonNavigator.cs:165` | Key names are not escaped in paths. A key containing `:` cannot be edited: the edit creates a nested twin and the payload check passes. Colliding paths hide a value from every diff. Confirmed (probe). | Escape `:` `[` `]` `=` in segments; until then reject duplicate flat paths and warn. |
| B6 | `ChangesVm.cs:433-438`, `PushVm.cs:442-463` | After a push, the edits of the tier selected *now* are dropped, not of the tier that was pushed. WPF leaves the picker enabled while busy. Confirmed by reading. | Capture the tier before the await; disable the picker while busy. |
| B7 | `LocalFileSourceProvider.cs:182-224` | A local-file save does not re-read the file between the check and the write, so a file changed in between is overwritten (only the `.bak` keeps it). Confirmed by reading. | Re-read in `SaveAsync`; refuse unless it equals `plan.LiveText`. |
| B8 | `VaultSettings.cs:764-866` | An unreadable `secrets.json` or `appsettings.json` (syntax error, file locked by the other front end) is read as empty and then saved, deleting other projects' tokens. A confirmed by reading; the two-app race is plausible. | Abort the save when a read failed; write both files via temp file + rename. |
| B9 | `VaultSettings.cs:169, 335`, `SourceProject.cs:29` | The case-insensitive dictionaries become case-sensitive after deserialisation. Renaming `config` → `Config` deletes the project's tokens; a tier key `Stage` is not found as `stage`. Confirmed (probe). | Re-wrap with `OrdinalIgnoreCase` after load. |
| B10 | `VaultVm.cs:1174` → `MainVm.cs:1017` | Sources → Load drops that tier's unsaved edits without asking. Confirmed. | Removed by item 3. |
| B11 | `MainVm.cs:692-695` | Edits on a tier that comes back UNAVAILABLE stay in the store: the Push button stays lit and the window opens empty. Confirmed. | Removed by item 3. |
| B12 | `Program.cs:56-73`, `MainWindow.xaml.cs` | Closing the window discards unsaved edits with no prompt, in both front ends. Confirmed. | Closing handler: cancel and open Pending changes when `HasUnsavedChanges`. |

### P1 — wrong behaviour

| # | Where | Problem | Fix |
|---|---|---|---|
| B13 | `MainVm.cs:565`, `:643-726` | No generation check on a Vault read: switching project during a slow read can put project A's documents in project B's window. | Generation counter; drop a superseded result. |
| B14 | `TiersVm.cs:377-399` | The "press Pull again to discard" flag never expires; an hour later one press discards everything. | Removed by item 3; otherwise tie the flag to the warned tier set. |
| B15 | `VaultVm.cs:855-937` | The Sources auto-save (600 ms) is not flushed on project switch or window close: it can save A's rows into B, or lose the last edit. | Capture the project name; flush before replacing the tab and on close. |
| B16 | `PushVm.cs:454`, `:483-504` | Push succeeds but the read-back fails: the Tier editor is left with no editor for that tier, then shows pre-push content as unmodified. | Adopt a document built from the pushed payload. |
| B17 | `JsonEditorVm.cs:2312`, `:2111` | An edit inside a keyed array element (`Serilog:WriteTo[Name=Seq]:…`) gets no change mark; with "Changed" on it cannot be reached. | Translate identity paths to positional before `KindOf`. |
| B18 | `JsonEditorView.xaml.cs:376` | WPF: Enter in the find box does nothing (`Key.Enter.ToString()` is `"Return"`). | Accept both; add a test. |
| B19 | `interop.js:63-77` | Photino on macOS: every shortcut tests `ctrlKey` only, so Cmd+Z, Cmd+F, Cmd+D do nothing, and Ctrl+D/F hijack macOS text keys. The Undo/Redo tooltips name the wrong keys. | Use `metaKey` on macOS; fix the titles. |
| B20 | `Modal.razor:10`, `DialogHost.razor` | Photino dialogs do not take or trap focus: Esc is dead until a click, Enter re-opens the dialog behind it with unobserved rows, Tab reaches Pull behind the push review. | Focus on first render, `inert` on `.app`, `@key` per view model. |
| B21 | `app.css:39`, `Program.cs:56-62` | No `min-width: 0` on the shell grid and no minimum window size: a long status line or a half-screen window clips the header buttons. Start size 1560×980 is larger than a 13–14" MacBook. Plausible. | `minmax(0, 1fr)`, `SetMinSize`, clamp the start size to the work area. |
| B22 | `SourcesTab.razor:35`, `app.css:307` | The path-picker dropdown and the ⋮ menu are clipped by the Sources card on short windows. | Do not clip that card, or position the menu `fixed`. |
| B23 | `VaultClient.cs:148-161`, `:245-504` | A KV mount with `/` in its name is split wrongly; `#`, `?`, `..` in a secret path are not encoded, so another secret can be read and written. | Longest-prefix mount match; escape each segment. |
| B24 | `Flattener.cs:142-184` | An empty array under a `keyedObjects` strategy flattens to nothing, so `[]` and "absent" compare equal. Confirmed (probe). | Emit a `[]` leaf. |
| B25 | `MultiDiff.cs:141`, `ArrayStrategy.cs:138` | Scalar arrays are compared as text joined with `", "`: `["a, b"]` equals `["a","b"]`, `[1,"2"]` equals `["1",2]`. Confirmed (probe). | Compare members element-wise with their kind. |
| B26 | `FlatConfig.cs:39-50` | `Subtree(prefix)` misses the children of an array node, so Promote on an array row answers "No source holds …". | Also match `prefix + "["`. |
| B27 | `LocalFileSourceProvider.cs:275-282` | The atomic write drops file permissions (0600 → 0644 on macOS/Linux), replaces a symlink with a file, and leaves a plaintext temp file if the rename fails. | Copy mode, resolve links, delete the temp in `finally`. |
| B28 | `VaultVm.cs:980-986`, `:1227-1297`, `:960-991` | Apply clears `NeedsApply` set during its own read; a Test can pass for a path retyped meanwhile; Apply has no catch (a bad `tiers.json` leaves "Rebuilding…"). | Compare signatures around the await; `BusyGuard`. |
| B29 | `ProjectsVm.cs:191-208`, `:292-306` | A project name containing `:` leaves its tokens in `secrets.json` after delete or rename. | Reject `:` in names. |

### P2 — smaller

- **B30** `TierEditorTab.razor:461`, `ObservingComponent.cs:37`: one subscription per tree row is added on every tree rebuild and never released; the tab slows down over a session.
- **B31** `RawDiffVm.cs:257`, `PushVm.cs:342`, `VaultVm.cs:1044`, `NodeHistoryVm.cs:350`: collections filled one `Add` at a time cause one Blazor render per item (seconds for a 3,000-line diff). Use `BulkObservableCollection.ReplaceAll`.
- **B32** `interop.js:79-82`, `App.razor:294`: Ctrl+F is swallowed on every tab, and the find flag is set while a diff is showing.
- **B33** `JsonEditorVm.cs:1277-1317`, `:844-851`: tree rebuilds leave `SelectedNode` on a discarded row; in WPF expanding a node may empty the pane. Plausible for WPF.
- **B34** `MainVm.cs:1082-1133`: replaced view models are not disposed; an open History keeps reading Vault after a Pull, and Text diff's chosen sides reset on every tab switch after an edit.
- **B35** `OrdinalJsonWriter.cs:39`: line endings come from `Environment.NewLine`, so a file saved on macOS then Windows flips every line.
- **B36** `LocalFileSourceProvider.cs:258`, `VaultPusher.cs:99`, `TierDocument.cs:154`: dates formatted with the current culture; under `fa-IR` a backup stamp and the "created" time come out in the Persian calendar. Pass `InvariantCulture`.
- **B37** `VaultBrowser.cs:193-224`: Search spends its 400-listing budget on leaf secrets, ignores cancellation, and merges paths that differ only by case.
- **B38** `RestartTrigger.cs:176-195`: a connection dropped by the restarting service is reported as a hard failure, inviting a second restart. Plausible.
- **B39** `MultiDiff.cs:261`: a row's class comes from the first tier that holds it, so a value rule (URL, IP) colours the row differently depending on tier order.
- **B40** `JsonCompareVm.cs:135-160`: one side's load error is wiped when the other side loads.
- **B41** `EditVm.cs:448-457`: a failure on a later tier leaves earlier tiers applied but not published to the grid. Plausible.
- **B42** Front-end drift: double-click to toggle a row and focus handling exist in WPF only (`AllTiersTab.razor:153`, `TierEditorTab.razor:148`, `HistoryPanel.razor`, `RestartCallDialog`).
- **B43** macOS, needs a Mac to confirm: select-all on focus in the Address field (`SourcesTab.razor:110`), the "All files" filter in the file dialog (`PhotinoPlatform.cs:68`), the clipboard toast that always says "Copied" (`PhotinoPlatform.cs:43`), virtualised grid row height (`AllTiersTab.razor:152`), `CodePane.razor:57` first-render race.
