"""inspect_workbook step contract tests (WKFINOPS-848).

Mirrors the C# step's accepted keys and rejections
(XlsxWinWorker/StepRunner.cs RunInspectWorkbook, InspectWorkbookManifestTests)
at the Python schema layer: what the worker accepts validates, and what the
worker rejects at run time fails schema validation up front where the field
shape can carry it.
"""

from __future__ import annotations

import pytest

from control_plane.dry_run import simulate_transitions
from control_plane.errors import ContractError
from control_plane.schemas import validate_job

SHA256_HEX = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
SHA256_HEX_UPPER = SHA256_HEX.upper()

VALID_INSPECT_JOB = {
    "schema_version": "2.0",
    "idempotency_key": "inspect-001",
    "steps": [
        {
            "type": "inspect_workbook",
            "workbook_path": "C:\\jobs\\template.xlsx",
            "expected_sha256": SHA256_HEX,
            "output_path": "C:\\jobs\\evidence\\inspect.json",
            "adjacent_ranges": [
                {"sheet": "ByClinicY", "address": "A1:B4"},
                {"sheet": "ClinicByPracticeF", "address": "T11:U36", "max_cells": 200},
            ],
            "pivot_cells_max": 500,
            "filter_items_max": 50,
        }
    ],
}


def test_valid_inspect_step_passes() -> None:
    validate_job(VALID_INSPECT_JOB)  # must not raise


def test_minimal_inspect_step_passes_with_defaults() -> None:
    job = {
        "schema_version": "2.0",
        "idempotency_key": "inspect-002",
        "steps": [
            {
                "type": "inspect_workbook",
                "workbook_path": "template.xlsx",
                "output_path": "inspect.json",
            }
        ],
    }

    validate_job(job)  # must not raise


def test_expected_sha256_accepts_uppercase_hex() -> None:
    # The worker's IsSha256Hex uses Uri.IsHexDigit, which accepts both cases.
    job = {
        **VALID_INSPECT_JOB,
        "steps": [
            {**VALID_INSPECT_JOB["steps"][0], "expected_sha256": SHA256_HEX_UPPER}
        ],
    }

    validate_job(job)  # must not raise


def test_missing_output_path_is_rejected() -> None:
    step = dict(VALID_INSPECT_JOB["steps"][0])
    del step["output_path"]
    job = {**VALID_INSPECT_JOB, "steps": [step]}

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_missing_workbook_path_is_rejected() -> None:
    step = dict(VALID_INSPECT_JOB["steps"][0])
    del step["workbook_path"]
    job = {**VALID_INSPECT_JOB, "steps": [step]}

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_non_hex_expected_sha256_is_rejected() -> None:
    bad_sha = "g" * 64
    job = {
        **VALID_INSPECT_JOB,
        "steps": [{**VALID_INSPECT_JOB["steps"][0], "expected_sha256": bad_sha}],
    }

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_wrong_length_expected_sha256_is_rejected() -> None:
    job = {
        **VALID_INSPECT_JOB,
        "steps": [{**VALID_INSPECT_JOB["steps"][0], "expected_sha256": SHA256_HEX[:63]}],
    }

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_unknown_extra_property_is_rejected() -> None:
    job = {
        **VALID_INSPECT_JOB,
        "steps": [{**VALID_INSPECT_JOB["steps"][0], "shell_command": "rm -rf /"}],
    }

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_pivot_cells_max_below_default_is_accepted_not_rejected() -> None:
    # The worker clamps a non-positive cap to the 20000 default
    # (CapturePivotBody) instead of rejecting it, so the schema mirrors the
    # clamp: any integer validates.
    for value in (0, -5):
        job = {
            **VALID_INSPECT_JOB,
            "steps": [{**VALID_INSPECT_JOB["steps"][0], "pivot_cells_max": value}],
        }

        validate_job(job)  # must not raise


def test_filter_items_max_and_max_cells_mirror_the_same_clamp() -> None:
    job = {
        **VALID_INSPECT_JOB,
        "steps": [
            {
                **VALID_INSPECT_JOB["steps"][0],
                "filter_items_max": 0,
                "adjacent_ranges": [{"sheet": "S", "address": "A1:B2", "max_cells": -1}],
            }
        ],
    }

    validate_job(job)  # must not raise


def test_adjacent_range_missing_sheet_is_rejected() -> None:
    # The worker fails INSPECT_RANGE_INVALID on an empty sheet or address;
    # the schema carries the non-empty requirement up front.
    job = {
        **VALID_INSPECT_JOB,
        "steps": [
            {
                **VALID_INSPECT_JOB["steps"][0],
                "adjacent_ranges": [{"address": "A1:B4"}],
            }
        ],
    }

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_adjacent_range_unknown_property_is_rejected() -> None:
    job = {
        **VALID_INSPECT_JOB,
        "steps": [
            {
                **VALID_INSPECT_JOB["steps"][0],
                "adjacent_ranges": [{"sheet": "S", "address": "A1", "formula": "=1+1"}],
            }
        ],
    }

    with pytest.raises(ContractError) as excinfo:
        validate_job(job)

    assert excinfo.value.code == "SCHEMA_INVALID"


def test_inspect_step_coexists_with_other_step_types() -> None:
    job = {
        "schema_version": "2.0",
        "idempotency_key": "inspect-mixed",
        "steps": [
            {"type": "open", "workbook_path": "C:\\jobs\\template.xlsx", "read_only": True},
            {**VALID_INSPECT_JOB["steps"][0]},
            {"type": "recalc"},
        ],
    }

    validate_job(job)  # must not raise


def test_inspect_step_dry_run_simulates_a_legal_sequence() -> None:
    for job in (VALID_INSPECT_JOB,):
        states = simulate_transitions(job)

        assert states[-1] == "SUCCEEDED"
        assert "INSPECTING_WORKBOOK" in states
        assert "VALIDATING" in states
