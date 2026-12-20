using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using XlsxWinContracts;

namespace XlsxWinWorker;

/// <summary>
/// Executes one job step against an already-started ExcelSession, emitting a
/// phase-transition WorkerEvent (using JobStates names) before doing the
/// work, and returning a StepResult (result.schema.json shape) either way.
/// </summary>
internal sealed class StepRunner
{
    // How often RefreshOneConnection's polling loop emits a still-alive
    // heartbeat event while a single connection's refresh is still in
    // progress -- independent of, and much less frequent than, the 200ms
    // polling tick itself (a heartbeat every 200ms would be noise, not a
    // heartbeat). See RefreshOneConnection. Production always uses this
    // default; the constructor's optional override exists purely so
    // XlsxWinWorker.Tests can exercise the exact same heartbeat-emission
    // code path deterministically and quickly (see RefreshHeartbeatTests),
    // without waiting on a real 5-second interval or depending on a real
    // Excel connection's own refresh timing (which -- see
    // supervisor/README.md's "Heartbeat" notes -- is often not something a
    // test can control).
    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(5);

    private readonly ExcelSession _session;
    private readonly EventWriter _events;
    private readonly string _runId;
    private readonly JobTimeouts _timeouts;
    private readonly TimeSpan _heartbeatInterval;

    private ComGateway Gateway => _session.Gateway;

    public StepRunner(ExcelSession session, EventWriter events, string runId, JobTimeouts timeouts, TimeSpan? heartbeatInterval = null)
    {
        _session = session;
        _events = events;
        _runId = runId;
        _timeouts = timeouts;
        _heartbeatInterval = heartbeatInterval ?? DefaultHeartbeatInterval;
    }

    public StepResult Run(int index, JobStep step)
    {
        // Reset once per step (not once per job, not once per outgoing COM
        // call): each step's own result message should report only that
        // step's own retry count -- see ComMessageFilter's doc comment and
        // AppendRetrySuffix below.
        ComMessageFilter.Current?.ResetRetryAttempts();

        return step switch
        {
            OpenStep s => RunOpen(index, s),
            RefreshStep s => RunRefresh(index, s),
            RecalcStep s => RunRecalc(index, s),
            SaveAsStep s => RunSaveAs(index, s),
            RunApprovedMacroStep s => RunMacro(index, s),
            InspectWorkbookStep s => RunInspectWorkbook(index, s),
            CompositeTableStep s => new CompositeNativeRunner(_session, _events, _runId, _timeouts).Run(index, s),
            _ => Fail(index, step.GetType().Name, "UNKNOWN_STEP_TYPE", $"Unsupported step type: {step.GetType().Name}"),
        };
    }

    private void Emit(string phase, string? message = null, int? excelPid = null) =>
        _events.Emit(new WorkerEvent { RunId = _runId, Phase = phase, Message = message, ExcelPid = excelPid });

    private StepResult RunOpen(int index, OpenStep step)
    {
        Emit("OPENING_WORKBOOK", $"Opening '{step.WorkbookPath}'.");
        try
        {
            _session.Open(step.WorkbookPath, step.ReadOnly ?? false, step.UpdateLinks ?? false);
            return Succeed(index, "open", $"Opened '{step.WorkbookPath}'.");
        }
        catch (Exception ex)
        {
            return Fail(index, "open", "OPEN_WORKBOOK_FAILED", ex.Message);
        }
    }

    private StepResult RunRefresh(int index, RefreshStep step)
    {
        Emit("REFRESHING_CONNECTIONS", "Enumerating workbook connections.");

        var workbook = _session.Workbook;
        if (workbook is null)
        {
            return Fail(index, "refresh", "NO_WORKBOOK_OPEN", "No workbook is open to refresh.");
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(_timeouts.RefreshTotalSeconds);
        var wanted = step.Connections.All ? null : new HashSet<string>(step.Connections.Names, StringComparer.OrdinalIgnoreCase);

        var failures = new List<string>();
        var refreshedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        dynamic? connections = null;
        try
        {
            try
            {
                connections = workbook.Connections;
            }
            catch (Exception ex)
            {
                // A transient RPC/disconnected COM error accessing the
                // Connections property itself must not propagate out of
                // StepRunner.Run: unlike every other step handler in this file,
                // this used to be unguarded, so a COM hiccup here would crash the
                // worker process outright with no FAILED step recorded and no
                // final result.json written for this run.
                return Fail(index, "refresh", "REFRESH_FAILED", $"Failed to access workbook connections: {ex.Message}");
            }

            try
            {
                foreach (dynamic connection in connections)
                {
                    try
                    {
                        string connectionName;
                        try
                        {
                            connectionName = connection.Name;
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"<unknown connection>: failed to read connection name: {ex.Message}");
                            continue;
                        }

                        try
                        {
                            if (wanted is not null && !wanted.Contains(connectionName))
                            {
                                continue;
                            }

                            RefreshOneConnection(connection, deadline);
                            refreshedNames.Add(connectionName);
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"{connectionName}: {ex.Message}");
                        }
                    }
                    finally
                    {
                        // Release this Connection RCW before the enumerator
                        // advances. Confirmed root cause (not a guess): a
                        // genuine Power-Query/OLEDB-backed connection object
                        // left unreleased here keeps EXCEL.EXE alive for
                        // minutes after Application.Quit(), even though the
                        // refresh itself already completed in seconds -- see
                        // README.md's power_query_minimal finding. This is
                        // the standard COM-interop rule (every intermediate
                        // object obtained via property/collection access
                        // needs an explicit Marshal.ReleaseComObject; a
                        // variable going out of scope is not enough, since
                        // Excel won't exit until every outstanding COM
                        // reference is released, and the .NET GC alone can
                        // take multiple collection cycles to get there).
                        ReleaseComObject(connection);
                    }
                }
            }
            catch (Exception ex)
            {
                // The foreach enumerator itself (MoveNext/Current on the COM
                // collection) can throw independently of any per-connection
                // work. Converting this to a REFRESH_FAILED step result -- rather
                // than letting it crash the worker process -- is exactly the
                // robustness this supervisor exists to add.
                return Fail(index, "refresh", "REFRESH_FAILED", $"Failed while enumerating workbook connections: {ex.Message}");
            }
        }
        finally
        {
            if (connections is not null)
            {
                ReleaseComObject(connections);
            }
        }

        if (wanted is not null)
        {
            foreach (var missingName in wanted.Where(name => !refreshedNames.Contains(name)))
            {
                if (!failures.Any(f => f.StartsWith(missingName + ":", StringComparison.OrdinalIgnoreCase)))
                {
                    failures.Add($"{missingName}: connection not found in workbook.");
                }
            }
        }

        if (failures.Count > 0)
        {
            return Fail(index, "refresh", "REFRESH_FAILED", string.Join("; ", failures));
        }

        return Succeed(index, "refresh", $"Refreshed {refreshedNames.Count} connection(s) individually (no RefreshAll).");
    }

    /// <summary>Internal (not private) purely so RefreshHeartbeatTests can
    /// drive this exact code path against a plain fake `dynamic` connection
    /// object -- no real Excel/COM involved -- to prove the heartbeat
    /// mechanism itself deterministically. Real callers only ever reach this
    /// through RunRefresh.</summary>
    internal void RefreshOneConnection(dynamic connection, DateTime deadline)
    {
        // Prefer synchronous refresh where the connection type honors
        // BackgroundQuery; poll .Refreshing afterwards regardless, since some
        // connection types ignore BackgroundQuery entirely.
        TrySetBackgroundQueryOff(connection);

        connection.Refresh();

        // Heartbeat while this connection is still refreshing, so a
        // long-running refresh has a periodic still-alive signal in
        // events.jsonl distinct from the one-time phase-transition event
        // RunRefresh already emits at the start of the whole refresh step.
        // Reuses the existing REFRESHING_CONNECTIONS phase name (rather than
        // inventing a new JobStates/state_machine.py phase) with a
        // distinguishing Message instead -- see StepRunner's class doc and
        // supervisor/README.md's "Heartbeat" section for why.
        //
        // Real-world caveat (see supervisor/README.md's "Heartbeat" notes,
        // confirmed via direct COM probing, not guessed): this loop only
        // gets a chance to run at all for connection types/providers where
        // WorkbookConnection.Refresh() itself returns before the underlying
        // data fetch is actually done, with .Refreshing then continuing to
        // report true for a while. For an OLEDB/ODBC provider that fully
        // honors TrySetBackgroundQueryOff's BackgroundQuery=false request
        // (confirmed true of the Power-Query/Mashup OLEDB connections this
        // codebase's own fixtures use), Refresh() itself blocks synchronously
        // for the connection's entire duration, and this loop runs for well
        // under one polling tick -- no heartbeat fires, correctly, because
        // there is no "still waiting" period left to report on.
        var lastHeartbeatUtc = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            if (!IsStillRefreshing(connection))
            {
                return;
            }

            if (DateTime.UtcNow - lastHeartbeatUtc >= _heartbeatInterval)
            {
                Emit("REFRESHING_CONNECTIONS", "heartbeat: still refreshing.");
                lastHeartbeatUtc = DateTime.UtcNow;
            }

            MessagePump.PumpingDelay(TimeSpan.FromMilliseconds(200));
        }

        throw new TimeoutException($"Connection '{connection.Name}' did not finish refreshing within the refresh deadline.");
    }

    private static void TrySetBackgroundQueryOff(dynamic connection)
    {
        dynamic? oledb = null;
        try
        {
            oledb = connection.OLEDBConnection;
            if (oledb is not null)
            {
                oledb.BackgroundQuery = false;
            }
        }
        catch
        {
            // Not every connection exposes OLEDBConnection; ignore.
        }
        finally
        {
            if (oledb is not null)
            {
                ReleaseComObject(oledb);
            }
        }

        dynamic? odbc = null;
        try
        {
            odbc = connection.ODBCConnection;
            if (odbc is not null)
            {
                odbc.BackgroundQuery = false;
            }
        }
        catch
        {
            // Not every connection exposes ODBCConnection; ignore.
        }
        finally
        {
            if (odbc is not null)
            {
                ReleaseComObject(odbc);
            }
        }
    }

    private static bool IsStillRefreshing(dynamic connection)
    {
        dynamic? oledb = null;
        try
        {
            oledb = connection.OLEDBConnection;
            if (oledb is not null && (bool)oledb.Refreshing)
            {
                return true;
            }
        }
        catch
        {
            // Connection type does not expose OLEDBConnection at all.
        }
        finally
        {
            if (oledb is not null)
            {
                ReleaseComObject(oledb);
            }
        }

        dynamic? odbc = null;
        try
        {
            odbc = connection.ODBCConnection;
            if (odbc is not null && (bool)odbc.Refreshing)
            {
                return true;
            }
        }
        catch
        {
            // Connection type does not expose ODBCConnection at all.
        }
        finally
        {
            if (odbc is not null)
            {
                ReleaseComObject(odbc);
            }
        }

        // Worksheet/text/model/etc. connection types don't expose a Refreshing
        // flag at all -- treat Refresh() having returned as completion.
        return false;
    }

    /// <summary>Releases one COM RCW, best-effort. Every intermediate COM
    /// object this file obtains via property/collection access on a
    /// Workbook/Connections/Connection (never just the top-level
    /// Workbook/Application ExcelSession.cs already handles) needs this --
    /// letting a local `dynamic` variable go out of scope is not enough;
    /// Excel will not actually exit until every outstanding COM reference is
    /// released, and relying on the .NET GC alone to get there can take
    /// multiple collection cycles. See RunRefresh's finally blocks for the
    /// confirmed real-world consequence of skipping this.</summary>
    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(comObject))
            {
                Marshal.ReleaseComObject(comObject);
            }
        }
        catch
        {
            // best-effort, mirroring ExcelSession.cs's own ReleaseComObject.
        }
    }

    private StepResult RunRecalc(int index, RecalcStep step)
    {
        Emit("CALCULATING", $"mode={step.Mode}");

        var app = _session.App;
        var timeoutSeconds = step.TimeoutSeconds ?? _timeouts.CalculationSeconds;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);

        try
        {
            if (string.Equals(step.Mode, "normal", StringComparison.OrdinalIgnoreCase))
            {
                app.Calculate();
            }
            else
            {
                app.CalculateFullRebuild();
            }

            while ((int)app.CalculationState != ExcelConstants.XlDone)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return Fail(index, "recalc", "CALCULATION_TIMEOUT", $"Calculation did not reach xlDone within {timeoutSeconds}s.");
                }

                MessagePump.PumpingDelay(TimeSpan.FromMilliseconds(200));
            }

            return Succeed(index, "recalc", "Calculation reached xlDone.");
        }
        catch (Exception ex)
        {
            return Fail(index, "recalc", "CALCULATION_FAILED", ex.Message);
        }
    }

    private StepResult RunSaveAs(int index, SaveAsStep step)
    {
        Emit("SAVING", $"Saving to '{step.OutputPath}'.");

        if (File.Exists(step.OutputPath) && step.Overwrite != true)
        {
            return Fail(index, "save_as", "OUTPUT_EXISTS",
                $"'{step.OutputPath}' already exists and overwrite was not explicitly requested.");
        }

        try
        {
            _session.SaveAs(step.OutputPath);
            return Succeed(index, "save_as", $"Saved to '{step.OutputPath}'.");
        }
        catch (Exception ex)
        {
            return Fail(index, "save_as", "SAVE_FAILED", ex.Message);
        }
    }

    private StepResult RunMacro(int index, RunApprovedMacroStep step)
    {
        Emit("RUNNING_APPROVED_MACRO", $"macro_name={step.MacroName}");

        // Explicitly deferred to a later increment -- see README.md
        // "Explicitly deferred". This is a deliberate, visible failure, not a
        // silent no-op: re-enabling AutomationSecurity around a macro call and
        // allowlist-checking the macro name is real work this increment does
        // not implement.
        return Fail(
            index,
            "run_approved_macro",
            "MACRO_EXECUTION_DEFERRED",
            $"run_approved_macro ('{step.MacroName}') is not implemented in this increment. " +
            "See supervisor/README.md, 'Explicitly deferred to a later increment'.");
    }

    /// <summary>
    /// Read-only inspection step. Opens the declared workbook read-only in the
    /// already-contained Excel session (the supervisor's Job Object owns the
    /// EXCEL.EXE PID, so a forced timeout terminates it exactly as for any
    /// other step), captures the workbook's observable state, closes it
    /// without saving, and writes one report JSON to the step's output_path.
    ///
    /// Repair state is measured, not asserted: no Excel COM surface exposes a
    /// "repaired on load" flag, so the step hashes the file before the open,
    /// immediately after the open, and after the close, and diffs the
    /// workbook's directory for files that appeared during the open. A change
    /// to any of the three hashes, or a new non-lock file, is reported as
    /// repair evidence (<c>repaired: true</c>) -- an in-place repair rewrites
    /// the package, and a recovered copy appears beside it.
    /// </summary>
    private StepResult RunInspectWorkbook(int index, InspectWorkbookStep step)
    {
        const string stepType = "inspect_workbook";
        var clock = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(step.WorkbookPath))
        {
            return Fail(index, stepType, "INSPECT_WORKBOOK_PATH_MISSING", "inspect_workbook requires workbook_path.");
        }

        var workbookPath = Path.GetFullPath(step.WorkbookPath);
        if (!File.Exists(workbookPath))
        {
            return Fail(index, stepType, "INSPECT_WORKBOOK_NOT_FOUND", $"'{workbookPath}' does not exist.");
        }

        if (string.IsNullOrWhiteSpace(step.OutputPath))
        {
            return Fail(index, stepType, "INSPECT_OUTPUT_PATH_MISSING",
                "inspect_workbook requires output_path; an inspection with no persisted report cannot be verified.");
        }

        var outputPath = Path.GetFullPath(step.OutputPath);
        if (string.Equals(outputPath, workbookPath, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(index, stepType, "INSPECT_OUTPUT_EQUALS_WORKBOOK",
                "inspect_workbook output_path must differ from workbook_path; inspection never writes the workbook.");
        }

        if (File.Exists(outputPath))
        {
            return Fail(index, stepType, "INSPECT_OUTPUT_EXISTS",
                $"'{outputPath}' already exists; inspection evidence is written once.");
        }

        if (!string.IsNullOrEmpty(step.ExpectedSha256) && !IsSha256Hex(step.ExpectedSha256))
        {
            return Fail(index, stepType, "INSPECT_EXPECTED_SHA256_INVALID",
                "expected_sha256 must be exactly 64 hexadecimal characters when declared.");
        }

        foreach (var range in step.AdjacentRanges)
        {
            if (string.IsNullOrWhiteSpace(range.Sheet) || string.IsNullOrWhiteSpace(range.Address))
            {
                return Fail(index, stepType, "INSPECT_RANGE_INVALID",
                    "Every adjacent_ranges entry requires a non-empty sheet and address.");
            }
        }

        var shaBeforeOpen = ComputeFileSha256(workbookPath);
        if (!string.IsNullOrEmpty(step.ExpectedSha256)
            && !string.Equals(shaBeforeOpen, step.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return FailWithDetails(index, stepType, "INSPECT_WORKBOOK_SHA256_MISMATCH",
                $"Workbook SHA-256 {shaBeforeOpen} does not match expected {step.ExpectedSha256}; inspection refused before opening.",
                new Dictionary<string, object?>
                {
                    ["expected_sha256"] = step.ExpectedSha256,
                    ["observed_sha256"] = shaBeforeOpen,
                });
        }

        var directory = Path.GetDirectoryName(workbookPath) ?? ".";
        var filesBefore = SnapshotDirectory(directory);

        Emit("OPENING_WORKBOOK", $"Opening '{workbookPath}' read-only for inspection.");
        try
        {
            _session.Open(workbookPath, readOnly: true, updateLinks: false);
        }
        catch (Exception ex)
        {
            return Fail(index, stepType, "INSPECT_OPEN_FAILED", ex.Message);
        }

        List<object?> sheets;
        List<object?> tables;
        Dictionary<string, object?> pivotCaches;
        List<object?> pivotReports;
        List<object?> adjacentRanges;
        var rangeErrors = new List<string>();
        string workbookName;
        bool readOnly;
        int fileFormat;
        string shaAfterOpen;

        try
        {
            var workbook = _session.Workbook ?? throw new InvalidOperationException("No workbook is open.");
            Emit("VALIDATING", "Capturing workbook, Table, Pivot, and declared-range evidence (read-only).");

            workbookName = Gateway.Invoke("VALIDATING", "Workbook.Name", () => (string)workbook.Name);
            readOnly = Gateway.Invoke("VALIDATING", "Workbook.ReadOnly", () => (bool)workbook.ReadOnly);
            fileFormat = Gateway.Invoke("VALIDATING", "Workbook.FileFormat", () => (int)workbook.FileFormat);

            sheets = CaptureSheets(workbook);
            tables = CaptureTables(workbook);
            pivotCaches = CapturePivotCaches(workbook);
            pivotReports = CapturePivotReports(workbook, step.PivotCellsMax, step.FilterItemsMax);
            adjacentRanges = CaptureAdjacentRanges(workbook, step, rangeErrors);

            shaAfterOpen = ComputeFileSha256(workbookPath);
        }
        catch (Exception ex)
        {
            TryCloseInspectedWorkbook();
            return Fail(index, stepType, "INSPECT_CAPTURE_FAILED", ex.Message);
        }

        string? closeError = null;
        try
        {
            Emit("VALIDATING", "Closing the inspected workbook without saving.");
            _session.CloseWorkbook(false);
        }
        catch (Exception ex)
        {
            closeError = ex.Message;
        }

        var shaAfterClose = ComputeFileSha256(workbookPath);
        var newFiles = SnapshotDirectory(directory);
        newFiles.ExceptWith(filesBefore);
        var repairArtifacts = newFiles
            .Where(name => !name.StartsWith("~$", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var bytesUnchanged = string.Equals(shaBeforeOpen, shaAfterOpen, StringComparison.Ordinal)
            && string.Equals(shaBeforeOpen, shaAfterClose, StringComparison.Ordinal);
        var repaired = !bytesUnchanged || repairArtifacts.Count > 0;

        var report = new Dictionary<string, object?>
        {
            ["schema_version"] = "1.0",
            ["step"] = stepType,
            ["workbook_path"] = workbookPath,
            ["expected_sha256"] = string.IsNullOrEmpty(step.ExpectedSha256) ? null : step.ExpectedSha256,
            ["observed_sha256"] = shaBeforeOpen,
            ["elapsed_seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3),
            ["open"] = new Dictionary<string, object?>
            {
                ["opened"] = true,
                ["read_only_requested"] = true,
                ["read_only_reported"] = readOnly,
                ["update_links"] = false,
                ["workbook_name"] = workbookName,
                ["file_format"] = fileFormat,
                ["excel_pid"] = _session.ExcelProcessId,
                ["containment"] = "excel_pid_job_object",
                ["save_requested"] = false,
                ["closed"] = closeError is null,
                ["close_error"] = closeError,
            },
            ["repair_state"] = new Dictionary<string, object?>
            {
                ["sha256_before_open"] = shaBeforeOpen,
                ["sha256_after_open"] = shaAfterOpen,
                ["sha256_after_close"] = shaAfterClose,
                ["bytes_unchanged"] = bytesUnchanged,
                ["new_files"] = newFiles.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList(),
                ["repair_artifacts"] = repairArtifacts,
                ["repaired"] = repaired,
                ["method"] = "before/after SHA-256 plus directory diff; Excel COM exposes no repair flag",
            },
            ["sheet_count"] = sheets.Count,
            ["sheets"] = sheets,
            ["table_count"] = tables.Count,
            ["tables"] = tables,
            ["pivot_caches"] = pivotCaches,
            ["pivot_report_count"] = pivotReports.Count,
            ["pivot_reports"] = pivotReports,
            ["adjacent_ranges"] = adjacentRanges,
            ["adjacent_range_errors"] = rangeErrors,
        };

        var reportJson = JsonSerializer.Serialize(report);
        try
        {
            var outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }

            File.WriteAllText(outputPath, reportJson);
        }
        catch (Exception ex)
        {
            return Fail(index, stepType, "INSPECT_OUTPUT_WRITE_FAILED", ex.Message);
        }

        var reportSha = ComputeBytesSha256(System.Text.Encoding.UTF8.GetBytes(reportJson));
        var summary = new Dictionary<string, object?>
        {
            ["report_path"] = outputPath,
            ["report_sha256"] = reportSha,
            ["observed_sha256"] = shaBeforeOpen,
            ["repaired"] = repaired,
            ["sheets"] = sheets.Count,
            ["tables"] = tables.Count,
            ["pivot_caches"] = pivotCaches["count"],
            ["pivot_reports"] = pivotReports.Count,
            ["adjacent_ranges"] = adjacentRanges.Count,
            ["elapsed_seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3),
        };
        var summaryJson = JsonSerializer.Serialize(summary);

        if (rangeErrors.Count > 0)
        {
            return FailWithDetails(index, stepType, "INSPECT_RANGE_FAILED",
                $"Inspection report written to '{outputPath}' but {rangeErrors.Count} declared adjacent range(s) could not be captured.",
                new Dictionary<string, object?>
                {
                    ["report_path"] = outputPath,
                    ["report_sha256"] = reportSha,
                    ["range_errors"] = rangeErrors,
                });
        }

        return Succeed(index, stepType, summaryJson);
    }

    private void TryCloseInspectedWorkbook()
    {
        try
        {
            _session.CloseWorkbook(false);
        }
        catch
        {
            // Best-effort: the supervisor's Job Object still owns the Excel PID.
        }
    }

    private List<object?> CaptureSheets(dynamic workbook)
    {
        dynamic? worksheets = null;
        var sheets = new List<object?>();
        try
        {
            worksheets = Gateway.Acquire("VALIDATING", "Workbook.Worksheets", () => workbook.Worksheets);
            var count = Gateway.Invoke("VALIDATING", "Worksheets.Count", () => (int)worksheets.Count);
            for (var index = 1; index <= count; index++)
            {
                dynamic? sheet = null;
                dynamic? usedRange = null;
                dynamic? usedRows = null;
                dynamic? usedColumns = null;
                var entry = new Dictionary<string, object?>();
                try
                {
                    sheet = Gateway.Acquire("VALIDATING", "Worksheets.Item", () => worksheets.Item(index));
                    entry["index"] = index;
                    entry["name"] = Gateway.Invoke("VALIDATING", "Worksheet.Name", () => (string)sheet.Name);
                    entry["visible"] = Gateway.Invoke("VALIDATING", "Worksheet.Visible", () => (int)sheet.Visible);
                    try
                    {
                        usedRange = Gateway.Acquire("VALIDATING", "Worksheet.UsedRange", () => sheet.UsedRange);
                        usedRows = Gateway.Acquire("VALIDATING", "UsedRange.Rows", () => usedRange.Rows);
                        usedColumns = Gateway.Acquire("VALIDATING", "UsedRange.Columns", () => usedRange.Columns);
                        entry["used_range"] = Gateway.Invoke("VALIDATING", "Range.Address", () => (string)usedRange.Address);
                        entry["rows"] = Gateway.Invoke("VALIDATING", "UsedRange.Rows.Count", () => (int)usedRows.Count);
                        entry["columns"] = Gateway.Invoke("VALIDATING", "UsedRange.Columns.Count", () => (int)usedColumns.Count);
                        entry["cells"] = Gateway.Invoke("VALIDATING", "UsedRange.Count", () => (int)usedRange.Count);
                    }
                    catch (Exception ex)
                    {
                        entry["used_range_error"] = ex.Message;
                    }
                    finally
                    {
                        Gateway.Release(usedColumns);
                        Gateway.Release(usedRows);
                        Gateway.Release(usedRange);
                    }

                    sheets.Add(entry);
                }
                finally
                {
                    Gateway.Release(sheet);
                }
            }
        }
        finally
        {
            Gateway.Release(worksheets);
        }

        return sheets;
    }

    private List<object?> CaptureTables(dynamic workbook)
    {
        dynamic? worksheets = null;
        var tablesOut = new List<object?>();
        try
        {
            worksheets = Gateway.Acquire("VALIDATING", "Workbook.Worksheets", () => workbook.Worksheets);
            var sheetCount = Gateway.Invoke("VALIDATING", "Worksheets.Count", () => (int)worksheets.Count);
            for (var sheetIndex = 1; sheetIndex <= sheetCount; sheetIndex++)
            {
                dynamic? sheet = null;
                dynamic? tables = null;
                try
                {
                    sheet = Gateway.Acquire("VALIDATING", "Worksheets.Item", () => worksheets.Item(sheetIndex));
                    var sheetName = Gateway.Invoke("VALIDATING", "Worksheet.Name", () => (string)sheet.Name);
                    tables = Gateway.Acquire("VALIDATING", "Worksheet.ListObjects", () => sheet.ListObjects);
                    var tableCount = Gateway.Invoke("VALIDATING", "ListObjects.Count", () => (int)tables.Count);
                    for (var tableIndex = 1; tableIndex <= tableCount; tableIndex++)
                    {
                        dynamic? table = null;
                        dynamic? tableRange = null;
                        dynamic? listRows = null;
                        dynamic? listColumns = null;
                        dynamic? sort = null;
                        dynamic? sortFields = null;
                        var entry = new Dictionary<string, object?> { ["sheet"] = sheetName };
                        try
                        {
                            table = Gateway.Acquire("VALIDATING", "ListObjects.Item", () => tables.Item(tableIndex));
                            entry["name"] = Gateway.Invoke("VALIDATING", "ListObject.Name", () => (string)table.Name);
                            tableRange = Gateway.Acquire("VALIDATING", "ListObject.Range", () => table.Range);
                            entry["ref"] = Gateway.Invoke("VALIDATING", "ListObject.Range.Address", () => (string)tableRange.Address);
                            entry["source_type"] = Gateway.Invoke("VALIDATING", "ListObject.SourceType", () => (int)table.SourceType);
                            entry["show_totals"] = Gateway.Invoke("VALIDATING", "ListObject.ShowTotals", () => (bool)table.ShowTotals);

                            listRows = Gateway.Acquire("VALIDATING", "ListObject.ListRows", () => table.ListRows);
                            entry["body_row_count"] = Gateway.Invoke("VALIDATING", "ListRows.Count", () => (int)listRows.Count);

                            listColumns = Gateway.Acquire("VALIDATING", "ListObject.ListColumns", () => table.ListColumns);
                            var columnCount = Gateway.Invoke("VALIDATING", "ListColumns.Count", () => (int)listColumns.Count);
                            var headers = new List<string>();
                            for (var columnIndex = 1; columnIndex <= columnCount; columnIndex++)
                            {
                                dynamic? column = null;
                                try
                                {
                                    column = Gateway.Acquire("VALIDATING", "ListColumns.Item", () => listColumns.Item(columnIndex));
                                    headers.Add(Gateway.Invoke("VALIDATING", "ListColumn.Name", () => (string)column.Name));
                                }
                                finally
                                {
                                    Gateway.Release(column);
                                }
                            }

                            entry["headers"] = headers;
                            entry["header_count"] = headers.Count;
                            entry["unique_header_count"] = headers.Distinct(StringComparer.Ordinal).Count();

                            sort = Gateway.Acquire("VALIDATING", "ListObject.Sort", () => table.Sort);
                            sortFields = Gateway.Acquire("VALIDATING", "Sort.SortFields", () => sort.SortFields);
                            var sortCount = Gateway.Invoke("VALIDATING", "SortFields.Count", () => (int)sortFields.Count);
                            if (sortCount == 0)
                            {
                                entry["saved_sort"] = null;
                            }
                            else
                            {
                                dynamic? field = null;
                                dynamic? key = null;
                                var sorts = new List<object?>();
                                try
                                {
                                    var firstColumnNumber = Gateway.Invoke("VALIDATING", "ListObject.Range.Column", () => (int)tableRange.Column);
                                    for (var sortIndex = 1; sortIndex <= sortCount; sortIndex++)
                                    {
                                        field = Gateway.Acquire("VALIDATING", "SortFields.Item", () => sortFields.Item(sortIndex));
                                        key = Gateway.Acquire("VALIDATING", "SortField.Key", () => field.Key);
                                        var sortColumn = Gateway.Invoke("VALIDATING", "SortField.Key.Column", () => (int)key.Column);
                                        var offset = sortColumn - firstColumnNumber;
                                        sorts.Add(new Dictionary<string, object?>
                                        {
                                            ["column_index"] = offset + 1,
                                            ["column"] = offset >= 0 && offset < headers.Count ? headers[offset] : null,
                                            ["order"] = Gateway.Invoke("VALIDATING", "SortField.Order", () => (int)field.Order),
                                        });
                                        Gateway.Release(key);
                                        Gateway.Release(field);
                                        key = null;
                                        field = null;
                                    }
                                }
                                finally
                                {
                                    Gateway.Release(key);
                                    Gateway.Release(field);
                                }

                                entry["saved_sort"] = new Dictionary<string, object?>
                                {
                                    ["count"] = sortCount,
                                    ["fields"] = sorts,
                                };
                            }

                            tablesOut.Add(entry);
                        }
                        finally
                        {
                            Gateway.Release(sortFields);
                            Gateway.Release(sort);
                            Gateway.Release(listColumns);
                            Gateway.Release(listRows);
                            Gateway.Release(tableRange);
                            Gateway.Release(table);
                        }
                    }
                }
                finally
                {
                    Gateway.Release(tables);
                    Gateway.Release(sheet);
                }
            }
        }
        finally
        {
            Gateway.Release(worksheets);
        }

        return tablesOut;
    }

    private Dictionary<string, object?> CapturePivotCaches(dynamic workbook)
    {
        dynamic? caches = null;
        var cachesOut = new List<object?>();
        var count = 0;
        try
        {
            caches = Gateway.Acquire("VALIDATING", "Workbook.PivotCaches", () => workbook.PivotCaches());
            count = Gateway.Invoke("VALIDATING", "PivotCaches.Count", () => (int)caches.Count);
            for (var index = 1; index <= count; index++)
            {
                dynamic? cache = null;
                var entry = new Dictionary<string, object?> { ["index"] = index };
                try
                {
                    cache = Gateway.Acquire("VALIDATING", "PivotCaches.Item", () => caches.Item(index));
                    try
                    {
                        entry["record_count"] = Gateway.Invoke("VALIDATING", "PivotCache.RecordCount", () => (int)cache.RecordCount);
                    }
                    catch (Exception ex)
                    {
                        entry["record_count_error"] = ex.Message;
                    }

                    try
                    {
                        entry["source_type"] = Gateway.Invoke("VALIDATING", "PivotCache.SourceType", () => (int)cache.SourceType);
                    }
                    catch (Exception ex)
                    {
                        entry["source_type_error"] = ex.Message;
                    }

                    try
                    {
                        entry["source_data"] = NormalizeValue(
                            Gateway.Invoke("VALIDATING", "PivotCache.SourceData", () => (object?)cache.SourceData));
                    }
                    catch (Exception ex)
                    {
                        entry["source_data_error"] = ex.Message;
                    }

                    cachesOut.Add(entry);
                }
                finally
                {
                    Gateway.Release(cache);
                }
            }
        }
        finally
        {
            Gateway.Release(caches);
        }

        return new Dictionary<string, object?>
        {
            ["count"] = count,
            ["caches"] = cachesOut,
        };
    }

    private List<object?> CapturePivotReports(dynamic workbook, int pivotCellsMax, int filterItemsMax)
    {
        dynamic? worksheets = null;
        var reportsOut = new List<object?>();
        try
        {
            worksheets = Gateway.Acquire("VALIDATING", "Workbook.Worksheets", () => workbook.Worksheets);
            var sheetCount = Gateway.Invoke("VALIDATING", "Worksheets.Count", () => (int)worksheets.Count);
            for (var sheetIndex = 1; sheetIndex <= sheetCount; sheetIndex++)
            {
                dynamic? sheet = null;
                dynamic? reports = null;
                try
                {
                    sheet = Gateway.Acquire("VALIDATING", "Worksheets.Item", () => worksheets.Item(sheetIndex));
                    var sheetName = Gateway.Invoke("VALIDATING", "Worksheet.Name", () => (string)sheet.Name);
                    reports = Gateway.Acquire("VALIDATING", "Worksheet.PivotTables", () => sheet.PivotTables());
                    var reportCount = Gateway.Invoke("VALIDATING", "PivotTables.Count", () => (int)reports.Count);
                    for (var reportIndex = 1; reportIndex <= reportCount; reportIndex++)
                    {
                        dynamic? report = null;
                        var entry = new Dictionary<string, object?> { ["sheet"] = sheetName };
                        try
                        {
                            report = Gateway.Acquire("VALIDATING", "PivotTables.Item", () => reports.Item(reportIndex));
                            entry["name"] = Gateway.Invoke("VALIDATING", "PivotTable.Name", () => (string)report.Name);
                            entry["cache_index"] = Gateway.Invoke("VALIDATING", "PivotTable.CacheIndex", () => (int)report.CacheIndex);
                            entry["table_range1"] = TryRangeAddress("PivotTable.TableRange1", () => report.TableRange1);
                            entry["table_range2"] = TryRangeAddress("PivotTable.TableRange2", () => report.TableRange2);
                            entry["page_fields"] = CapturePageFields(report, filterItemsMax);
                            entry["body_values"] = CapturePivotBody(report, pivotCellsMax);
                            reportsOut.Add(entry);
                        }
                        finally
                        {
                            Gateway.Release(report);
                        }
                    }
                }
                finally
                {
                    Gateway.Release(reports);
                    Gateway.Release(sheet);
                }
            }
        }
        finally
        {
            Gateway.Release(worksheets);
        }

        return reportsOut;
    }

    private List<object?> CapturePageFields(dynamic report, int filterItemsMax)
    {
        dynamic? pageFields = null;
        var fieldsOut = new List<object?>();
        try
        {
            try
            {
                pageFields = Gateway.Acquire("VALIDATING", "PivotTable.PageFields", () => report.PageFields);
            }
            catch
            {
                return fieldsOut;
            }

            var count = Gateway.Invoke("VALIDATING", "PageFields.Count", () => (int)pageFields.Count);
            for (var index = 1; index <= count; index++)
            {
                dynamic? field = null;
                dynamic? items = null;
                var entry = new Dictionary<string, object?>();
                try
                {
                    field = Gateway.Acquire("VALIDATING", "PageFields.Item", () => pageFields.Item(index));
                    entry["name"] = Gateway.Invoke("VALIDATING", "PivotField.Name", () => (string)field.Name);
                    entry["position"] = Gateway.Invoke("VALIDATING", "PivotField.Position", () => (int)field.Position);

                    try
                    {
                        entry["current_page"] = ReadCurrentPage(field);
                    }
                    catch (Exception ex)
                    {
                        entry["current_page_error"] = ex.Message;
                    }

                    var multipleItems = false;
                    try
                    {
                        multipleItems = Gateway.Invoke("VALIDATING", "PivotField.EnableMultiplePageItems",
                            () => (bool)field.EnableMultiplePageItems);
                    }
                    catch
                    {
                        // Field does not support multiple page items; single selection applies.
                    }

                    entry["enable_multiple_items"] = multipleItems;

                    var selected = new List<object?>();
                    var itemCount = 0;
                    var examined = 0;
                    try
                    {
                        items = Gateway.Acquire("VALIDATING", "PivotField.PivotItems", () => field.PivotItems());
                        itemCount = Gateway.Invoke("VALIDATING", "PivotItems.Count", () => (int)items.Count);
                        var cap = filterItemsMax > 0 ? filterItemsMax : 200;
                        for (var itemIndex = 1; itemIndex <= itemCount && examined < cap; itemIndex++)
                        {
                            examined++;
                            dynamic? item = null;
                            try
                            {
                                item = Gateway.Acquire("VALIDATING", "PivotItems.Item", () => items.Item(itemIndex));
                                if (Gateway.Invoke("VALIDATING", "PivotItem.Visible", () => (bool)item.Visible))
                                {
                                    selected.Add(NormalizeValue(
                                        Gateway.Invoke("VALIDATING", "PivotItem.Name", () => (object?)item.Name)));
                                }
                            }
                            finally
                            {
                                Gateway.Release(item);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        entry["items_error"] = ex.Message;
                    }
                    finally
                    {
                        Gateway.Release(items);
                    }

                    entry["selected_items"] = selected;
                    entry["items_total"] = itemCount;
                    entry["items_examined"] = examined;
                    entry["truncated"] = examined < itemCount;
                    fieldsOut.Add(entry);
                }
                finally
                {
                    Gateway.Release(field);
                }
            }
        }
        finally
        {
            Gateway.Release(pageFields);
        }

        return fieldsOut;
    }

    /// <summary>PivotField.CurrentPage is a string for a page field showing all
    /// items and a PivotItem RCW for a single selected item; the RCW is read
    /// for its name and released outside the gateway's lease accounting (it
    /// was obtained through a property access, not Acquire).</summary>
    private object? ReadCurrentPage(dynamic field)
    {
        var currentPage = (object?)Gateway.Invoke("VALIDATING", "PivotField.CurrentPage",
            () => (object?)field.CurrentPage);
        if (currentPage is null)
        {
            return null;
        }

        if (currentPage is string text)
        {
            return text;
        }

        if (!Marshal.IsComObject(currentPage))
        {
            return NormalizeValue(currentPage);
        }

        try
        {
            dynamic item = currentPage;
            return (string)item.Name;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComObject(currentPage);
        }
    }

    private Dictionary<string, object?> CapturePivotBody(dynamic report, int pivotCellsMax)
    {
        var result = new Dictionary<string, object?>
        {
            ["body_range"] = null,
            ["rows"] = 0,
            ["columns"] = 0,
            ["cells_total"] = 0,
            ["cells_captured"] = 0,
            ["truncated"] = false,
            ["cells"] = new List<object?>(),
        };

        dynamic? body = null;
        try
        {
            try
            {
                body = Gateway.Acquire("VALIDATING", "PivotTable.DataBodyRange", () => report.DataBodyRange);
            }
            catch
            {
                return result;
            }

            if (body is null)
            {
                return result;
            }

            var firstRow = Gateway.Invoke("VALIDATING", "DataBodyRange.Row", () => (int)body.Row);
            var firstColumn = Gateway.Invoke("VALIDATING", "DataBodyRange.Column", () => (int)body.Column);
            dynamic? rows = null;
            dynamic? columns = null;
            int rowCount;
            int columnCount;
            try
            {
                rows = Gateway.Acquire("VALIDATING", "DataBodyRange.Rows", () => body.Rows);
                columns = Gateway.Acquire("VALIDATING", "DataBodyRange.Columns", () => body.Columns);
                rowCount = Gateway.Invoke("VALIDATING", "DataBodyRange.Rows.Count", () => (int)rows.Count);
                columnCount = Gateway.Invoke("VALIDATING", "DataBodyRange.Columns.Count", () => (int)columns.Count);
            }
            finally
            {
                Gateway.Release(columns);
                Gateway.Release(rows);
            }

            var cells = ReadRangeCells(body, firstRow, firstColumn, rowCount, columnCount,
                pivotCellsMax > 0 ? pivotCellsMax : 20000, captureFormulas: false);

            result["body_range"] = Gateway.Invoke("VALIDATING", "DataBodyRange.Address", () => (string)body.Address);
            result["rows"] = rowCount;
            result["columns"] = columnCount;
            result["cells_total"] = rowCount * columnCount;
            result["cells_captured"] = cells.Count;
            result["truncated"] = cells.Count < rowCount * columnCount;
            result["cells"] = cells;
            return result;
        }
        finally
        {
            Gateway.Release(body);
        }
    }

    private List<object?> CaptureAdjacentRanges(dynamic workbook, InspectWorkbookStep step, List<string> errors)
    {
        dynamic? worksheets = null;
        var rangesOut = new List<object?>();
        try
        {
            if (step.AdjacentRanges.Count == 0)
            {
                return rangesOut;
            }

            worksheets = Gateway.Acquire("VALIDATING", "Workbook.Worksheets", () => workbook.Worksheets);
            foreach (var spec in step.AdjacentRanges)
            {
                dynamic? sheet = null;
                dynamic? range = null;
                var entry = new Dictionary<string, object?>
                {
                    ["sheet"] = spec.Sheet,
                    ["address"] = spec.Address,
                };
                try
                {
                    try
                    {
                        sheet = Gateway.Acquire("VALIDATING", "Worksheets.Item", () => worksheets.Item(spec.Sheet));
                    }
                    catch (Exception ex)
                    {
                        entry["error"] = $"Worksheet '{spec.Sheet}' could not be resolved: {ex.Message}";
                        errors.Add($"{spec.Sheet}!{spec.Address}: worksheet not found");
                        rangesOut.Add(entry);
                        continue;
                    }

                    try
                    {
                        range = Gateway.Acquire("VALIDATING", "Worksheet.Range", () => sheet.Range[spec.Address]);
                    }
                    catch (Exception ex)
                    {
                        entry["error"] = $"Range '{spec.Address}' could not be resolved: {ex.Message}";
                        errors.Add($"{spec.Sheet}!{spec.Address}: range not found");
                        rangesOut.Add(entry);
                        continue;
                    }

                    var firstRow = Gateway.Invoke("VALIDATING", "Range.Row", () => (int)range.Row);
                    var firstColumn = Gateway.Invoke("VALIDATING", "Range.Column", () => (int)range.Column);
                    dynamic? rows = null;
                    dynamic? columns = null;
                    int rowCount;
                    int columnCount;
                    try
                    {
                        rows = Gateway.Acquire("VALIDATING", "Range.Rows", () => range.Rows);
                        columns = Gateway.Acquire("VALIDATING", "Range.Columns", () => range.Columns);
                        rowCount = Gateway.Invoke("VALIDATING", "Range.Rows.Count", () => (int)rows.Count);
                        columnCount = Gateway.Invoke("VALIDATING", "Range.Columns.Count", () => (int)columns.Count);
                    }
                    finally
                    {
                        Gateway.Release(columns);
                        Gateway.Release(rows);
                    }

                    var maxCells = spec.MaxCells > 0 ? spec.MaxCells : 5000;
                    var cells = ReadRangeCells(range, firstRow, firstColumn, rowCount, columnCount, maxCells, captureFormulas: true);
                    entry["resolved_range"] = Gateway.Invoke("VALIDATING", "Range.Address", () => (string)range.Address);
                    entry["rows"] = rowCount;
                    entry["columns"] = columnCount;
                    entry["cells_total"] = rowCount * columnCount;
                    entry["cells_captured"] = cells.Count;
                    entry["truncated"] = cells.Count < rowCount * columnCount;
                    entry["cells"] = cells;
                    rangesOut.Add(entry);
                }
                finally
                {
                    Gateway.Release(range);
                    Gateway.Release(sheet);
                }
            }
        }
        finally
        {
            Gateway.Release(worksheets);
        }

        return rangesOut;
    }

    /// <summary>Reads a bounded rectangular prefix of a range as per-cell
    /// address/value (and, when requested, formula) entries. The range is
    /// never read whole when it exceeds maxCells: a smaller sub-range is
    /// resolved from the same worksheet so a declared 16k-row range cannot
    /// materialise a huge SAFEARRAY.</summary>
    private List<object?> ReadRangeCells(
        dynamic range,
        int firstRow,
        int firstColumn,
        int rowCount,
        int columnCount,
        int maxCells,
        bool captureFormulas)
    {
        var total = rowCount * columnCount;
        var rowsToRead = rowCount;
        var columnsToRead = columnCount;
        if (maxCells > 0 && total > maxCells)
        {
            columnsToRead = Math.Min(columnCount, maxCells);
            rowsToRead = Math.Min(rowCount, Math.Max(1, maxCells / columnsToRead));
        }

        dynamic? sheet = null;
        dynamic? subRange = null;
        try
        {
            dynamic effective = range;
            if (rowsToRead != rowCount || columnsToRead != columnCount)
            {
                sheet = Gateway.Acquire("VALIDATING", "Range.Worksheet", () => range.Worksheet);
                var startAddress = $"{ColumnLetters(firstColumn)}{firstRow}";
                var endAddress = $"{ColumnLetters(firstColumn + columnsToRead - 1)}{firstRow + rowsToRead - 1}";
                subRange = Gateway.Acquire("VALIDATING", "Worksheet.Range", () => sheet.Range[startAddress, endAddress]);
                effective = subRange;
            }

            object? values = Gateway.Invoke("VALIDATING", "Range.Value2", () => (object?)effective.Value2);
            object? formulas = captureFormulas
                ? Gateway.Invoke("VALIDATING", "Range.Formula", () => (object?)effective.Formula)
                : null;
            var valueGrid = values as Array;
            var formulaGrid = formulas as Array;

            var cells = new List<object?>(rowsToRead * columnsToRead);
            for (var row = 0; row < rowsToRead; row++)
            {
                for (var column = 0; column < columnsToRead; column++)
                {
                    var value = valueGrid is null ? values : ArrayItem(valueGrid, row, column);
                    var entry = new Dictionary<string, object?>
                    {
                        ["address"] = $"{ColumnLetters(firstColumn + column)}{firstRow + row}",
                        ["value"] = NormalizeValue(value),
                    };
                    if (captureFormulas)
                    {
                        var formula = formulaGrid is null
                            ? formulas as string
                            : ArrayItem(formulaGrid, row, column) as string;
                        var hasFormula = !string.IsNullOrEmpty(formula)
                            && formula.StartsWith("=", StringComparison.Ordinal);
                        entry["has_formula"] = hasFormula;
                        entry["formula"] = hasFormula ? formula : null;
                    }

                    cells.Add(entry);
                }
            }

            return cells;
        }
        finally
        {
            Gateway.Release(subRange);
            Gateway.Release(sheet);
        }
    }

    private string? TryRangeAddress(string operation, Func<dynamic> acquireRange)
    {
        dynamic? range = null;
        try
        {
            range = Gateway.Acquire("VALIDATING", operation, acquireRange);
            return range is null ? null : Gateway.Invoke("VALIDATING", operation + ".Address", () => (string)range.Address);
        }
        catch
        {
            return null;
        }
        finally
        {
            Gateway.Release(range);
        }
    }

    /// <summary>SAFEARRAY indexing is lower-bound agnostic: a COM Range.Value2
    /// grid arrives either 1-based (two-dimensional) or, for single-row/
    /// single-column ranges, as a one-dimensional array.</summary>
    private static object? ArrayItem(Array? grid, int row, int column)
    {
        if (grid is null)
        {
            return null;
        }

        if (grid.Rank >= 2)
        {
            return grid.GetValue(grid.GetLowerBound(0) + row, grid.GetLowerBound(1) + column);
        }

        return grid.GetValue(grid.GetLowerBound(0) + row + column);
    }

    private static object? NormalizeValue(object? value) => value switch
    {
        null => null,
        DBNull => null,
        string text => text,
        bool flag => flag,
        double number => number,
        decimal number => (double)number,
        float number => (double)number,
        int number => (long)number,
        long number => number,
        short number => (long)number,
        byte number => (long)number,
        DateTime timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static bool IsSha256Hex(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string ColumnLetters(int number)
    {
        var result = "";
        while (number > 0)
        {
            number--;
            result = (char)('A' + number % 26) + result;
            number /= 26;
        }
        return result;
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static string ComputeBytesSha256(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant();
    }

    private static HashSet<string> SnapshotDirectory(string directory)
    {
        var snapshot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory))
        {
            return snapshot;
        }

        foreach (var file in Directory.GetFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (!string.IsNullOrEmpty(name))
            {
                snapshot.Add(name);
            }
        }

        return snapshot;
    }

    private StepResult FailWithDetails(
        int index,
        string type,
        string code,
        string message,
        Dictionary<string, object?> details) => new()
    {
        StepIndex = index,
        Type = type,
        Status = "failed",
        Message = AppendRetrySuffix(message),
        Error = new ErrorDetail { Code = code, Message = message, Details = details },
    };

    private StepResult Succeed(int index, string type, string message) => new()
    {
        StepIndex = index,
        Type = type,
        Status = "succeeded",
        Message = AppendRetrySuffix(message),
    };

    private StepResult Fail(int index, string type, string code, string message) => new()
    {
        StepIndex = index,
        Type = type,
        Status = "failed",
        // The Error.Message stays the raw failure reason (for programmatic
        // matching); the retry suffix is only appended to the human-facing
        // top-level Message, mirroring how Succeed reports it.
        Message = AppendRetrySuffix(message),
        Error = new ErrorDetail { Code = code, Message = message },
    };

    /// <summary>Appends "(retried COM call N times)" to a step's message when
    /// the IMessageFilter (see ComMessageFilter) had to retry at least one
    /// SERVERCALL_RETRYLATER response during this step -- silent otherwise.
    /// N is this step's own count only (reset in Run before dispatch), not a
    /// running total across the whole job.</summary>
    private static string AppendRetrySuffix(string message)
    {
        var retryAttempts = ComMessageFilter.Current?.RetryAttempts ?? 0;
        return retryAttempts > 0 ? $"{message} (retried COM call {retryAttempts} times)" : message;
    }
}
