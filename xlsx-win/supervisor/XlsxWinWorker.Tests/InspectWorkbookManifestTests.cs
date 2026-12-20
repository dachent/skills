using System.Text.Json;
using XlsxWinContracts;

namespace XlsxWinWorker.Tests;

/// <summary>
/// WKFINOPS-848: the inspect_workbook step must survive manifest
/// deserialization (the polymorphic "type" discriminator), keep every declared
/// field, and round-trip through serialize-and-reparse with its own type and
/// discriminator intact.
/// </summary>
public class InspectWorkbookManifestTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string InspectManifestJson = $$"""
    {
      "schema_version": "2.0",
      "idempotency_key": "inspect-37c6r",
      "steps": [
        {
          "type": "inspect_workbook",
          "workbook_path": "C:\\jobs\\template.xlsx",
          "expected_sha256": "{{Sha}}",
          "output_path": "C:\\jobs\\evidence\\inspect.json",
          "adjacent_ranges": [
            { "sheet": "ByClinicY", "address": "A1:B4" },
            { "sheet": "ClinicByPracticeF", "address": "T11:U36", "max_cells": 200 }
          ],
          "pivot_cells_max": 500,
          "filter_items_max": 50
        }
      ]
    }
    """;

    [Fact]
    public void Parses_inspect_workbook_step_and_fields()
    {
        var manifest = JobManifest.Parse(InspectManifestJson);
        var step = Assert.IsType<InspectWorkbookStep>(Assert.Single(manifest.Steps));

        Assert.Equal("C:\\jobs\\template.xlsx", step.WorkbookPath);
        Assert.Equal(Sha, step.ExpectedSha256);
        Assert.Equal("C:\\jobs\\evidence\\inspect.json", step.OutputPath);
        Assert.Equal(500, step.PivotCellsMax);
        Assert.Equal(50, step.FilterItemsMax);

        Assert.Equal(2, step.AdjacentRanges.Count);
        Assert.Equal("ByClinicY", step.AdjacentRanges[0].Sheet);
        Assert.Equal("A1:B4", step.AdjacentRanges[0].Address);
        Assert.Equal(5000, step.AdjacentRanges[0].MaxCells); // schema-documented default
        Assert.Equal(200, step.AdjacentRanges[1].MaxCells);
    }

    [Fact]
    public void Round_trips_through_serialize_and_reparse()
    {
        var original = JobManifest.Parse(InspectManifestJson);
        var json = original.ToJson();

        using var document = JsonDocument.Parse(json);
        var serializedStep = document.RootElement.GetProperty("steps")[0];
        Assert.Equal("inspect_workbook", serializedStep.GetProperty("type").GetString());

        var reparsed = JobManifest.Parse(json);
        var step = Assert.IsType<InspectWorkbookStep>(Assert.Single(reparsed.Steps));

        Assert.Equal("C:\\jobs\\template.xlsx", step.WorkbookPath);
        Assert.Equal(Sha, step.ExpectedSha256);
        Assert.Equal("C:\\jobs\\evidence\\inspect.json", step.OutputPath);
        Assert.Equal(500, step.PivotCellsMax);
        Assert.Equal(50, step.FilterItemsMax);
        Assert.Equal(2, step.AdjacentRanges.Count);
        Assert.Equal(200, step.AdjacentRanges[1].MaxCells);
    }

    [Fact]
    public void Minimal_inspect_step_uses_contract_defaults()
    {
        const string json = """
        {
          "schema_version": "2.0",
          "idempotency_key": "inspect-minimal",
          "steps": [
            {
              "type": "inspect_workbook",
              "workbook_path": "template.xlsx",
              "output_path": "inspect.json"
            }
          ]
        }
        """;

        var manifest = JobManifest.Parse(json);
        var step = Assert.IsType<InspectWorkbookStep>(Assert.Single(manifest.Steps));

        Assert.Equal("", step.ExpectedSha256);
        Assert.Equal(20000, step.PivotCellsMax);
        Assert.Equal(200, step.FilterItemsMax);
        Assert.Empty(step.AdjacentRanges);
    }

    [Fact]
    public void Inspect_step_coexists_with_other_step_types_in_order()
    {
        const string json = """
        {
          "schema_version": "2.0",
          "idempotency_key": "inspect-mixed",
          "steps": [
            { "type": "open", "workbook_path": "C:\\jobs\\template.xlsx", "read_only": true },
            { "type": "inspect_workbook", "workbook_path": "C:\\jobs\\template.xlsx", "output_path": "C:\\jobs\\inspect.json" },
            { "type": "recalc" }
          ]
        }
        """;

        var manifest = JobManifest.Parse(json);

        Assert.Equal(3, manifest.Steps.Count);
        Assert.IsType<OpenStep>(manifest.Steps[0]);
        Assert.IsType<InspectWorkbookStep>(manifest.Steps[1]);
        Assert.IsType<RecalcStep>(manifest.Steps[2]);
        Assert.True(((OpenStep)manifest.Steps[0]).ReadOnly);
    }
}
