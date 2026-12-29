# tools-mcp

An MCP server for [tools.encycam.com](https://tools.encycam.com), the cutting-tool catalogue for ENCY CAM. It works
from Cursor, Claude Code, Codex or Kimi.

A signed-in person tells their own agent what they need. The agent finds the tools on the site with that
person's account, checks what fits what, and puts the tools into a library in the person's account. ENCY opens
that library through the Tools catalogue extension. It is the tools.encycam.com counterpart of
[dmc-mcp](https://github.com/EncySoftware/dmc-mcp).

Version 0.15.0 adds four local commands for ENCY component libraries and `.mKit` files.
The simulation report includes operation start times and collision events on builds that provide them.
Use `list_ency_libraries` to see which kit features your installation supports.
Registration and saving an edited copy require local approval.

Version 0.14.1 checks for concurrent edits when adding or removing items on a shelf, on servers that support this check.
It also corrects the count of removed custom tools and stops a cancelled build or export while the file is downloading.

Version 0.14.0 changed what writing into an open ENCY project does, for those who have [switched it on](#change-the-open-ency-project).
Every write first opens a window on that computer and waits up to 30 minutes for a person to press Apply, so without a person at
the computer nothing is written. A project that has never been saved is refused, and so are units other than the project's and,
in a project with a machine kit, a tool from a file.

## What you can ask for

Your agent picks the tools; the tables show what there is, by what you want done. Whatever asks the site - the catalogue, your
shelves, a file - runs with your sign-in. The calculators and most of the commands for the open ENCY project need none.

### Find a tool

| Tool | What it does |
|---|---|
| `find_components` | Searches every kit and catalogue the account can see: words or a designation, kit, class code, family, machine type, maker, coating, coolant, shank, diameter range, what fits a given component, only what can go into a kit, and sorting. A thread is found however a catalogue writes it (`M10`, `1/4-20 UNC`, `thread=`, `pitchMm=`), and a whole part number with `exact=true`. A row gives the id, class, size, whether it can go into a kit, the files, and "goes into N, takes M" - with "no connection" where the maker gives no shank. At most 50 rows a page. |
| `search_options` | The values the search filters can take for the current search: classes with codes, families, makers, coatings, coolant, shanks and the diameter range. |
| `bulk_lookup_articles` | Looks up a list of up to 200 part numbers: which are in the catalogue, which have several candidates and which were not found. |
| `describe_component` | One component by id: every parameter its supplier publishes, its connection, and which files exist. |
| `compare_components` | Two to four components side by side, parameter by parameter, with the differences marked. |
| `find_component_analogs` | What could stand in for a component, from the same maker or another: candidates ranked by how well they match, with what differs. |
| `list_kits` | Our ready kits and the supplier catalogues, with items, how many can go into a kit, and downloads. A supplier catalogue is marked as one: pick from it with `find_components`. |
| `describe_kit` | One kit or catalogue: its description, its classes with codes and counts, and for our own kits every item with its parameters. |

### Put it together

| Tool | What it does |
|---|---|
| `what_fits` | What a component goes into and what it takes, with totals. |
| `check_fit` | Which of 2 to 50 hand-picked components takes which, checked before they are built. |
| `find_adapter_chain` | Finds a direct fit or a shortest chain of catalogued adapters between two component IDs, in either order. Resolve part numbers with `find_components` first. |
| `assemble_to_spindle` | The chain up to the part that mounts in the machine, with the number of other choices at each step, or why it stopped. Given the machine's spindle or turret station (HSK63, HSK-F63, HSK-T63, SK40, CAT40, BT40, Capto C6, VDI40, BMT55...), the shortest chain that ends on it, of parts that can all go into a kit wherever there is one. A turret block is the chain's last part. |
| `build_assembly_to_spindle` | The same chain worked out as a tool ready to keep on a shelf: its parts from the spindle down, the estimated gauge length, how rigid the stickout is, and whether the cutter is long enough for the depth you name. |

### Choose tools for an operation

| Tool | What it does |
|---|---|
| `find_tools_for_operation` | Tools for one operation from its dimensions in mm, before ENCY is opened: drilling, milling, countersinking, tapping, thread milling, reaming, turning, grooving and parting. It asks for the dimensions that are missing and says what it could not check. |
| `find_operation_drills` | Search by hole diameter and depth in mm. Returns compatible working lengths, matching personal assemblies first, and permitted supplier data for the requested material. Choose tip, full-diameter blind, or through depth with breakout. |
| `find_operation_mills` | Slot and shoulder milling. Enter available cutter width, depth and optionally the smallest inside corner radius and spindle interface. Larger fitting square end mills are shown first within each source. Follow `nextCursor` while `hasMore` is true. |
| `plan_tools_for_operations` | Plan tools for a sequence before creating operations. Supply an operation ID, geometry and machine for each step. It looks for a shared set within the catalogue pages requested and reports unanswered questions or additional pages. |

### Speeds and feeds

| Tool | What it does |
|---|---|
| `get_cutting_data` | Reads the manufacturer's cutting table for a component, optionally filtered by material group or material number. |
| `get_cutting_stats` | What shops have recorded for a component, without names: the median and the range of cutting speed, feed per tooth and depths of cut for each material and operation. |
| `review_cutting_conditions` | Match the supplier's article or series to the pass material, operation, axial/radial engagement and coolant. Review derived fixed pairs against documented machine limits and the rated components in a personal assembly. Staff access required. |
| `save_personal_cutting_setting` | Keep an operator-confirmed fixed RPM and feed with a test date and source for the exact personal setup. |

### Calculate

These need no sign-in: they work from the numbers you give.

| Tool | What it does |
|---|---|
| `calculate_cutting` | Spindle speed, table feed, chip thinning, removal rate, power and torque of a milling pass, with a warning where it is more than the machine has. |
| `check_assembly_clearance` | Whether an assembly will do: its stickout against the reach you need, how deep the shank is clamped, the risk of deflection, and the magazine's length and diameter limits. |
| `plan_linked_operations` | The steps a thread, a reamed hole, a pocket or a bore takes, in order and with their sizes - the tap drill, the reaming allowance - ready for `find_tools_for_operation`. |

### Keep tools on your shelves

A shelf is a library in your account. Every reply that leaves something in one ends with how to open it in ENCY: the Tools
catalogue extension lists the account's libraries.

| Tool | What it does |
|---|---|
| `whoami` | Who the agent works as: the account whose supplier catalogues and libraries it sees. |
| `list_libraries` | The person's libraries, with how many items each holds and how many of them are gone from the catalogue. |
| `show_library` | What a library holds, marking items the supplier has since withdrawn. |
| `create_library` | Creates a library, empty or with items. A library of the same name stops it unless `force=true`. |
| `add_to_library` | Adds components, custom tools and assemblies (`assemblies=[...]`) to a library and keeps what it holds. |
| `create_assembly` | Keeps a tool as it stands built at the machine - cutter in collet in chuck - as one item: its parts in the order they fit (the machine end first), T number, place, spindle (MAIN/SUB) and measured gauge length. |
| `update_assembly` | Changes the name, T number, place, spindle or measured gauge length of a saved assembly. |
| `remove_from_library` | Takes the named items out - components, custom tools, assemblies by their id - and keeps every other item as it is. Only on the person's request. |
| `rename_library` | Renames a library. |
| `delete_library` | Deletes a library for good. Only on the person's explicit request. |
| `audit_warehouse_shelf` | Goes through a shelf for trouble: two tools on one T number or pocket, parts gone from the catalogue, assemblies that do not fit the spindle you name, the same tool twice. |
| `check_shelf_assembly_gap` | The joint between two neighbouring parts of a saved assembly: the connections on both sides, the adapters that close it, and which of them the shelf holds. |
| `find_shelf_replacements` | What could replace a component on a shelf, also one that is gone from the catalogue, with what differs. |

### Take a file with you

| Tool | What it does |
|---|---|
| `build_kit` | Builds the chosen components plus custom tools into one `.mKit` and saves it. Up to 500. An insert picked with the holder it seats in gives the holder its corner radius. Names the parts that are not in the file, and why. |
| `build_gtc_package` | The chosen components as a GTC package - ISO 13399 p21 data, 3D models and pictures - for ENCY Equipment → Load GTC and other systems that read GTC. Only supplier catalogues' components with a GTC class go in; our own are left out and counted. Up to 500. |
| `build_custom_tool` | A tool the catalogue lacks, built by its numbers as an `.mKit`: drill, end mill (with a corner radius), ball nose, torus, face mill, spot or centre drill, countersink, chamfer mill, tap, reamer. A size may be given as a setup sheet writes it (`1/4in`, `#7`, `F`) and a tap by its thread (`M10`, `1/4-20 UNC`). A face mill says its `mount`: `arbor`, bolted by its `boreMm` (the standard bore of its diameter when left out), or `shank`, held by its `shankDiameterMm`. |
| `download_kit` | Saves one of **our** kits' files (`.mKit` / `.db`). It refuses a supplier catalogue: its file is raw catalogue data, which ENCY cannot open. |
| `save_component_file` | Saves the supplier's STEP model, drawing or photo, named after the component. |
| `export_library` | Saves a library as one `.mKit`. Says how many of its parts are gone from the catalogue, and which others are not in the file and why. |
| `export_shelf_gtc` | The catalogue parts of a shelf's saved assemblies as one GTC package, with what was left out and why. |
| `export_tool_list` | Saves the library's ENCY tool list as a `.tom` file, in mm or with `units` in inches as the project it is opened in has them, and reports how many assemblies were exported or omitted. |
| `export_assembly` | Saves one saved assembly as an ENCY `.sc12tool` file, in mm or inches like the tool list. |

### Look into the open ENCY project

On the Windows computer where ENCY has the project open; the hosted server does not have these. They need no sign-in, except
where a row says so.

| Tool | What it does |
|---|---|
| `list_ency_libraries` | List this ENCY instance's registered component libraries, paths and available kit APIs. Includes disabled entries. Use `offset` and `size` to page through the results. |
| `inspect_ency_kit` | Read a local `.mKit` file by absolute path. Pass `componentId` for connector codes, XYZ axes, translations in mm and origin fractions. The disk snapshot excludes unsaved edits. Omit `kitPath` for the current machine. If its file is missing, supported builds preview a kit from the schema in memory and discard it without saving. |
| `list_project_tools` | Read a running ENCY project's actual magazines, positions and tool captions. With multiple instances specify the process ID. |
| `list_tool_operations` | Find operation names and IDs by magazine and tool position. |
| `get_drilling_operation` | Read the selected ENCY drilling cycle, hole dimensions and workpiece material when set. Supply the project's displayed units. |
| `get_milling_operation` | Read the selected operation and recognized feature height and inside radius; unknown dimensions require input. |
| `get_selected_hole_features` | The holes ENCY recognizes in the selected geometry, before there is an operation: each stage with its depth, the entrance and the thread, in mm. |
| `get_operation_cutting_context` | An operation's current speed and feed with their units, its material, machine and tool. Use `apply_operation_cutting` with `previewOnly=true` before applying a reviewed condition or personal correction. |
| `find_tools_for_selected_operation` | Search installed tools, then matching personal assemblies and catalogue tools. Specify ENCY units. Recognized geometry comes from the selected project. Supply missing dimensions or confirm there is no inside corner. Each match reports required and available reach. Needs the sign-in. |
| `audit_project_tools` | Review all project operations, assigned tools, groups of holes, missing geometry and reasons a tool fails. Pass a personal library ID to compare recorded tools and magazine positions; that needs the sign-in. |
| `plan_project_tools` | Read the project's assigned tooling and geometry, fill missing dimensions by operation ID, and plan reuse in operation order. The project question list groups operations by missing field and machine/setup. Pass one setupAnswers entry per machine to fill missing material and spindle values. The result includes inputs for previewing installed replacements. With `includeCatalogue` it also looks for catalogue and personal shelf choices that still need installation; that needs the sign-in. |
| `remember_project_tool_answers` | Save or forget shop-supplied dimensions by operation ID on this computer. A change of the saved project or job geometry invalidates those answers. |
| `export_project_setup_sheet` | Save the open project's tooling setup sheet as a CSV for the operator. |
| `preview_project_tool_changes` | Preview replacements by installed tool ID and identity for each operation. Use the preview ID to simulate the proposed changes on a copy. |
| `simulate_project_tool_assemblies` | Recalculate and fast-simulate a temporary copy of the saved project, or of a snapshot you name, and report ENCY's error flags for each operation. On newer ENCY builds the report includes operation start times in minutes, recalculation flags, stop reason and up to 32 collision examples across the run. Check `collisionEvents.status` and each operation's `collisionsChecked`. Older versions can report settings without confirming the checks. ENCY can check only the holder on an abstract machine. A clean report does not guarantee clearance. Provide changes and previewId to simulate a proposed plan on its saved baseline. The result identifies the checked file by SHA-256. Gives up after 12 minutes, and runs one simulation at a time. For the run ENCY's own simulation parameters (collision detection and stops) are changed; the person's are put back or named in the reply, also those that an earlier run left changed when it was stopped. The open project is untouched. |

### Change the open ENCY project

On the same computer, and off by default: these write only when `TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES=1` is set in the local MCP
process environment (restart it after); otherwise they refuse.

Each of them first opens a window on that computer that shows the project and exactly what will change, and writes only after a
person has pressed Apply. Cancel, closing the window or no answer within 30 minutes is a no: nothing is written and the reply
says `declined`. If ENCY is late, the reply says for each operation or package whether it was applied, not applied or unknown.
A cancelled call gets no reply at all, so a later call of any tool, as a rule the next one, gives it, once: what was written, or
that nothing was. The same goes for a cancelled simulation. A write asked for before that reply was given is not made.

The window waits 30 minutes, but a client may give a call less time than that. When it cancels the call, the window closes and
nothing is written; after Apply, the write in hand is finished and no other is begun.

- **Codex** gives a call 60 seconds unless its table says otherwise: `setup` writes `tool_timeout_sec = 1860` there.
- **Kimi** gives a call 60 seconds unless its entry says otherwise: `setup` writes `"toolTimeoutMs": 1860000` there.
- **Claude Code** in the terminal waits as long as the window does: nothing to do.
- **Cursor** waits about an hour in the editor. Its command-line agent is reported to give a call about a minute, with no
  setting for it.
- **The Claude desktop app**, Claude Code in it included, is reported to end a call after about a minute and has no setting for
  it: the window has to be answered within that time there.

Save the project once first: a project that has never been saved is refused. So is a request in other units than the project's.
None of them saves the project: save it in ENCY to keep the changes.

| Tool | What it does |
|---|---|
| `register_ency_library` | Register a local `.mKit` as a personal component library once. ENCY keeps its path. Keep the file in place. |
| `copy_kit_with_connector` | Save an edited copy to a new local `.mKit` path. Specify a component ID and omit `socketId` for the plug. Supply one of `matrix` (right-handed unit vectors `xAxis`, `yAxis`, `zAxis` and `translationMm`) or `origin` (three fractions, each 0, 0.5 or 1). The copy is reopened and checked before it is delivered. The original, registered libraries and the project stay unchanged. |
| `install_shelf_in_project` | Install a saved shelf directly, returning magazine positions and the actual adapters from cutter to machine. Needs the sign-in. |
| `import_project_gtc` | Import a GTC zip (absolute path) into the indicated open project. Pass the PID and project path from `list_project_tools`. Reports the created library, actual slots and skipped tools. |
| `assign_installed_operation_tool` | Assign an existing project tool or magazine node, without importing it again. Rechecks the project, operation, tool identity and that the tool still has the size asked for. |
| `assign_operation_drill` | Import the chosen drill or saved assembly and assign it to the selected drilling operation. Pass its IDs from the search and operation readout. ENCY also overwrites the operation's speed, feed and coolant, and replaces the tool in every operation where the project already has it: the window and the reply say so. The tool file is asked in the units of the project. Not for a project with a machine kit. Needs the sign-in. |
| `assign_operation_mill` | The same for an end mill or saved assembly and the selected milling operation. Needs the sign-in. |
| `apply_operation_cutting` | Apply a speed and feed from a numbered article condition to a specific operation in the open project. Select the endpoint, units and project measurement system. The preview (`previewOnly=true`) always runs. Needs the sign-in. |
| `apply_project_tool_changes` | Assign the replacements of a preview, all in one go; it is listed only with the setting above. One window shows every before/after pair. Each assignment is checked again before it is made. The first failure stops the rest; changes already made stay in the open project. Where ENCY overwrites the speed, feed and coolant of an operation, the reply gives the old ones and the new ones; if the old ones cannot be read, nobody is asked and nothing is changed. |

Kit registration and connector editing require the corresponding APIs in the running ENCY installation.
Use `list_ency_libraries` to check availability and get the process ID and project path for confirmation.
The kit file and its contents are independent of the project's units.

## What it looks like

- *"Find a Capto C6 holder from Sandvik for a CNMG 120408 insert and put it in my 'Turning' library."*
  1. `find_components` finds the insert.
  2. `what_fits` finds the holders.
  3. `assemble_to_spindle` gives the chain to the machine.
  4. `list_libraries`, then `add_to_library` or `create_library`.
- *"What Iscar end mills Ø10–12 are there that can go into a kit?"* `search_options`, then `find_components`
  with `buildableOnly`.
- *"Make me a kit of these five and save it."* `build_kit`.
- *"The same five as GTC, for our tool management system."* `build_gtc_package`.
- *"A Ø7.3 drill, 90 mm long - there isn't one in the catalogue."* `build_custom_tool`, or `add_to_library`
  with a custom tool.
- *"Which of my libraries have items that are gone from the catalogue?"* `list_libraries` and `show_library`.

## Install (Cursor, Claude Code, Codex, Kimi)

It needs the .NET 8 SDK or newer. The tool rolls forward to a newer runtime when 8 is not installed.

```bash
dotnet tool install -g EncySoftware.ToolsMcp
tools-mcp setup
```

To update an existing installation, run `dotnet tool update -g EncySoftware.ToolsMcp` and restart the MCP client. With Codex
or Kimi and writing into the open project switched on, run `tools-mcp setup` once more: it gives them the time a write needs.
During NuGet indexing you can also install the `.nupkg` attached to the
[latest release](https://github.com/EncySoftware/tools-mcp/releases):
`dotnet tool install -g EncySoftware.ToolsMcp --add-source <folder with the .nupkg>`.

`setup` does four things, then you restart the editor:
- writes the `ency-tools` server into `~/.cursor/mcp.json`, and into `~/.kimi-code/mcp.json` when Kimi is on the machine,
  merging it with your other servers; Kimi's entry also gets `"toolTimeoutMs": 1860000` (see
  [Change the open ENCY project](#change-the-open-ency-project));
- registers it in Claude Code for your user, when Claude Code's CLI is installed;
- adds it to Codex's `config.toml`, when Codex is on the machine, with `tool_timeout_sec = 1860` (see
  [Change the open ENCY project](#change-the-open-ency-project)); a file that cannot take a table of its own for it (its
  `mcp_servers` written as one value) is left as it is, and `setup` says what to add;
- signs you in.

`--no-login` skips the sign-in. One sign-in serves every editor.

**Sign-in.** `tools-mcp login` opens the ENCY sign-in page in your browser.
- Use the same account as on tools.encycam.com.
- The tool keeps only a refresh token, in `%APPDATA%\tools-mcp\auth.json`, and never sees your password.
- Supplier catalogues are visible only to ENCY staff accounts (an encycam.com, encycam.io or sprut.ru address, or the ENCY company); any other sign-in sees ENCY's own open kits, as a guest does.
- The calculators and most of the commands for the open ENCY project work without it: the tables above say which.

**Something not working?** Run `tools-mcp doctor`. It prints one line per check:
- the sign-in;
- whether tools.encycam.com accepts the token, and whose it is;
- whether the server is registered in Cursor, Claude Code, Codex and Kimi.

**By hand instead of `setup`.** Run `tools-mcp login`, then put this in `~/.cursor/mcp.json`:

```json
{ "mcpServers": { "ency-tools": { "command": "tools-mcp" } } }
```

for Kimi in `~/.kimi-code/mcp.json`, with one line more, the time a write needs:

```json
{ "mcpServers": { "ency-tools": { "command": "tools-mcp",
                                  "toolTimeoutMs": 1860000 } } }
```

and for Codex `codex mcp add ency-tools -- tools-mcp` and then add the last line below to its table, or in
`~/.codex/config.toml`:

```toml
[mcp_servers.ency-tools]
command = "tools-mcp"
tool_timeout_sec = 1860
```

## Portable ENCY on Windows

The local server discovers ENCY installations under `Program Files\ENCY Software`. For a portable build,
set `TOOLS_MCP_TRUSTED_ENCY_EXE` in the local MCP server environment to the full path of one trusted executable,
for example `D:\ENCY\Bin64\ency.exe`. Restart the MCP server and call `list_project_tools`.
The setting accepts a single local executable. It does not enable project writes.

Only choose an installation whose entire Bin64 folder you trust. The worker loads code from that folder,
including `CAMIPC.Helper.dll` and `CAMIPC.Helper.Cam.dll`. The process picker skips installations
without both libraries. An explicit process ID is checked again by the worker.

## Files

Downloads and builds go to `Downloads\ENCY tools` unless a tool is given a `folder`. A file you already have is
never written over: a second `Kit.mKit` becomes `Kit (2).mKit`. The hosted server hands out links instead (below).

## What it will not do

- **Export a supplier catalogue wholesale.** The catalogues are closed to anonymous visitors.
  - A search page holds at most 50 rows.
  - `download_kit` refuses a supplier catalogue.
  - No tool returns a whole catalogue.
  - A kit or a library holds at most 500 items, as the server allows.
- **Change or delete a library you did not ask about.**
- **Overwrite a file.**
- **Reach the catalogue or a shelf without a sign-in.**

## Settings

| Variable | What it does |
|---|---|
| `TOOLS_API` | another API address (a test server); the default is in `src/Brand.cs` |
| `TOOLS_TOKEN` | a ready access token instead of the stored sign-in, for debugging and CI. It lives minutes. |
| `TOOLS_CLIENT_ID`, `TOOLS_KEYCLOAK_TOKEN_ENDPOINT` | another Keycloak client or server |
| `TOOLS_AUTH_FILE` | where the refresh token is kept (tests) |
| `TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES` | `1` lets the commands that change the open ENCY project write; without it they refuse |

## Hosted server (for Hermes)

`tools-mcp serve` runs the catalogue and shelf tools over MCP Streamable HTTP, for an agent that cannot start a local process. On the
tools server it answers at **`https://tools.encycam.com/mcp`**.

- **Every call is a person's.** It carries `Authorization: Bearer <access token>` of the person the agent works for: a
  `licsys` access token (not the ID or the refresh token) minted for a client named in `TOOLS_MCP_CLIENTS` (its `azp`)
  or for an audience named in `TOOLS_MCP_AUDIENCE` (with both set, a token must match both). The call runs with that token, so it sees that person's supplier
  catalogues and libraries. There is no key and no account of the server's own.
- A refused token gets `401` with `error="invalid_token"`: refresh it and repeat the request. `503` means Keycloak could
  not be reached to check it: try again in a minute. MCP clients that discover the sign-in themselves (RFC 9728) find
  the realm at `https://tools.encycam.com/.well-known/oauth-protected-resource/mcp`, which every 401 names.
- **Files come back as links.** Every tool that gives a file replies with
  `https://tools.encycam.com/mcp/files/<id>/<name>`. The link opens without a token for 1 hour, so the person can open it
  in a browser or a messenger. The tools offer no `folder` here and refuse one. GTC packages stream directly to disk and may fill the remaining share. Other files are limited to 100 MB each.
  The default share is 300 MB per person and 1 GB in total. A person named in `TOOLS_MCP_WIDE_SHARE` gets `TOOLS_MCP_WIDE_SHARE_GB` (4 GB) instead until
  `TOOLS_MCP_WIDE_SHARE_UNTIL`; meanwhile the total grows by as much, so everyone else keeps their room, and no link
  takes the disk below 5 GB free.
- **The token goes on to the site.** tools.encycam.com takes a token only from the clients its backend lists in
  `TOOLSDB_ACCEPTED_CLIENTS`, so the agent's client goes there too (`deploy/README-go-live.md` in tools-encycam-com).
  The server never stores, logs or echoes a token.
- **A log line a call:** the tool, the first 12 hex of the person's mark, and the `kit`, `classCode`, `page` and
  `pageSize` it was given. Not the account id, the name or what was searched for. The mark is an HMAC of the account
  with a key the server draws at start and never writes down: nobody who knows an id can work out its mark. The log
  goes to tools.encycam.com's own journal and is kept 14 days. Refused tokens get one line a minute for each reason.

| Variable | Default | Purpose |
|---|---|---|
| `TOOLS_MCP_CLIENTS` | none | comma-separated `azp` values a token must have; this or `TOOLS_MCP_AUDIENCE` is required |
| `TOOLS_MCP_AUDIENCE` | none | comma-separated `aud` values, one of which a token must carry |
| `TOOLS_MCP_ISSUER` | `https://webservices.encycam.com/keycloak/realms/licsys` | the realm whose access tokens are taken |
| `TOOLS_MCP_PUBLIC_URL` | `https://tools.encycam.com` | the site as clients see it: for the links, the 401 and the metadata |
| `TOOLS_MCP_DATA` | `/data` | where the links' files are kept |
| `TOOLS_MCP_WIDE_SHARE` | none | usernames or emails (as the token gives them, any case) whose links may hold more, for bulk work |
| `TOOLS_MCP_WIDE_SHARE_GB` | `4` | how much they may hold, 1 to 64 GB; the server's total grows by as much while it lasts |
| `TOOLS_MCP_WIDE_SHARE_UNTIL` | none | when that ends: a date (its start in UTC) or an ISO time; required with the names |

**Running it (operators).** On the tools server, once, with this repository's `deploy/` folder at hand:

    mkdir -p /opt/tools-mcp/data && chown 1654:1654 /opt/tools-mcp/data && chmod 700 /opt/tools-mcp/data
    cp deploy/tools-mcp.env.example /opt/tools-mcp/tools-mcp.env && chmod 600 /opt/tools-mcp/tools-mcp.env
    install -m 0644 deploy/tools-mcp.service /etc/systemd/system/
    systemctl daemon-reload && systemctl enable tools-mcp
    sh deploy/update.sh <version>

The unit logs to the journal namespace `tools`, which `/etc/systemd/journald@tools.conf` (`deploy/journald@tools.conf`
in tools-encycam-com) keeps 14 days. Then put `deploy/nginx-tools-mcp.conf` into the site's `server` block
(`/etc/nginx/sites-enabled/tools.encycam.com`) and run `nginx -t && systemctl reload nginx`. After that,
`sh deploy/update.sh <version>` for every release. The container listens on `127.0.0.1:8097`, with 512 MB of memory. At
startup `journalctl --namespace=tools -u tools-mcp` says who may come in and whether the realm's keys could be fetched.

## Development

```bash
dotnet test tests/ToolsMcp.Tests.csproj
```

The design and the plan it was built from are in `docs/superpowers/`.

## Releases

Push a version tag (`v<version>`). `publish-tool.yml` then:
- tests;
- packs with that version;
- attaches the package to the GitHub release;
- pushes it to nuget.org through trusted publishing.

To set the publishing up once on nuget.org, add a trusted publishing policy for this repository and the workflow
file `publish-tool.yml`, as for `EncySoftware.DmcMcp`.
