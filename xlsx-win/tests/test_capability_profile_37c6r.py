"""WKFINOPS-848/1068: the beta 37x6 replace profile and unchanged 15x3 behavior.

The 37-column / 6-report / one-cache audit-ledger topology was added as an
experimental profile (848) and qualified to beta. WKFINOPS-1068 gives it the
``min_windows_build`` / ``min_excel_build`` / ``min_dotnet_runtime`` floors its
siblings carry, so host auto-update drift above the certified values WARNs
instead of refusing the pivot; below a floor still fails closed. The
pre-existing profiles must keep behaving exactly as before.
"""

from __future__ import annotations

import pytest

from control_plane.capabilities import admit_manifest, load_profiles
from control_plane.errors import ContractError
from test_composite_contract import _manifest

PROFILE_ID = "excel64_table_pivot_replace_37c6r_v1"
REPLACE_V1_ID = "excel64_table_pivot_replace_v1"


def _roles(columns: int, writable_runs: int) -> list[str]:
    """Return ``columns`` roles forming exactly ``writable_runs`` writable runs."""
    roles = ["writable" if index % 2 == 0 else "calculated" for index in range(writable_runs * 2 - 1)]
    roles.extend(["calculated"] * (columns - len(roles)))
    return roles


def _replace_manifest(
    columns: int = 37,
    reports: int = 6,
    writable_runs: int = 1,
    profile: str = PROFILE_ID,
) -> dict:
    manifest = _manifest("replace_table_data")
    operation = manifest["steps"][0]
    roles = _roles(columns, writable_runs)
    names = [f"LedgerColumn{index:02d}" for index in range(1, columns + 1)]
    operation["capability_profile"] = profile
    operation["table"].update(
        existing_body_rows=100,
        final_body_rows=90,
        column_count=columns,
        writable_runs=writable_runs,
        columns=[
            {"name": name, "role": role, "logical_type": "text"}
            for name, role in zip(names, roles)
        ],
    )
    operation["source"].update(
        row_count=90,
        column_count=columns,
        encoded_bytes=15000000,
        text_bytes=9000000,
        cardinality=[90] * columns,
        writable_runs=writable_runs,
    )
    operation["dependent_pivots"].update(cache_count=1, report_count=reports)
    # replace_v1 still requires a saved-sort descriptor; the 37c6r profile is
    # finalized from its measured template, which carries none (plan v5 §5.3).
    if profile == REPLACE_V1_ID:
        operation["table"]["saved_sort"] = {
            "column": names[0],
            "direction": "descending",
            "behavior": "preserve_descriptor_do_not_reapply",
        }
    return manifest


def _environment(profile: dict) -> dict:
    env = profile["environment"]
    return {
        "windows_build": env["windows_builds"][0],
        "excel_build": env["excel_builds"][0],
        "office_bitness": env["office_bitness"],
        "dotnet_runtime": env["dotnet_runtime"],
        "locale": env["locales"][0],
        "date_system": env["date_systems"][0],
    }


def test_37c6r_profile_is_beta_with_version_floors() -> None:
    profile = load_profiles()[PROFILE_ID]

    assert profile["status"] == "beta"
    assert profile["operation"] == "replace_table_data"
    assert profile["limits"]["columns"] == {"min": 37, "max": 37}
    assert profile["limits"]["pivot_caches"] == {"min": 1, "max": 1}
    assert profile["limits"]["pivot_reports"] == {"min": 6, "max": 6}
    # Provisional until the minted template is measured (plan v5 section 5.3).
    assert profile["limits"]["writable_runs"] == {"min": 1, "max": 8}

    # WKFINOPS-1068: floors at the certified values; the lists stay as evidence.
    env = profile["environment"]
    assert env["min_windows_build"] == "10.0.26300"
    assert env["min_excel_build"] == "16.0.20723.20002"
    assert env["min_dotnet_runtime"] == "10.0.15"
    assert env["windows_builds"] == ["10.0.26300"]
    assert env["excel_builds"] == ["16.0.20723.20002"]
    assert env["dotnet_runtime"] == "10.0.15"

    assert profile["qualification"] == {
        "minimum_complete_jobs": 59,
        "completed_clean_jobs": 59,
        "mandatory_fault_points_complete": True,
        "exact_fixture_complete": True,
        "frozen_slo_seconds": 900,
    }


def test_37x6_replace_topology_is_admitted_as_beta() -> None:
    admitted = admit_manifest(_replace_manifest())

    assert admitted["profile"]["id"] == PROFILE_ID
    assert admitted["profile"]["status"] == "beta"
    assert len(admitted["sha256"]) == 64


@pytest.mark.parametrize(
    ("columns", "reports", "expected_check"),
    [
        (15, 6, "columns"),
        (37, 3, "pivot_reports"),
        (36, 6, "columns"),
        (38, 6, "columns"),
    ],
)
def test_37c6r_profile_rejects_other_topologies(
    columns: int, reports: int, expected_check: str
) -> None:
    with pytest.raises(ContractError) as excinfo:
        admit_manifest(_replace_manifest(columns=columns, reports=reports))

    assert excinfo.value.code == "CAPABILITY_PROFILE_INVALID"
    assert any(
        failure.get("limit") == expected_check
        for failure in excinfo.value.details["failures"]
    )


def test_writable_runs_above_the_provisional_range_fail_closed() -> None:
    with pytest.raises(ContractError) as excinfo:
        admit_manifest(_replace_manifest(writable_runs=9))

    assert excinfo.value.code == "CAPABILITY_PROFILE_INVALID"
    failure = next(
        failure
        for failure in excinfo.value.details["failures"]
        if failure.get("limit") == "writable_runs"
    )
    assert failure["actual"] == 9
    assert failure["allowed"] == {"min": 1, "max": 8}


def test_exact_declared_environment_is_admitted() -> None:
    profile = load_profiles()[PROFILE_ID]

    admit_manifest(_replace_manifest(), environment=_environment(profile))


def test_wkfinops_1068_host_drift_above_floors_is_admitted_with_warnings(
    caplog: pytest.LogCaptureFixture,
) -> None:
    # The 2026-12 host: Excel 20723 -> 20813 and .NET 10.0.15 -> 10.0.16.
    profile = load_profiles()[PROFILE_ID]
    drifted = _environment(profile)
    drifted.update(excel_build="16.0.20813.20006", dotnet_runtime="10.0.16")

    with caplog.at_level("WARNING", logger="control_plane.capabilities"):
        admit_manifest(_replace_manifest(), environment=drifted)

    assert "uncertified Excel build 16.0.20813.20006" in caplog.text
    assert "uncertified .NET runtime 10.0.16" in caplog.text


@pytest.mark.parametrize(
    ("check", "value", "floor_key"),
    [
        ("excel_build", "16.0.20722.20002", "min_excel_build"),
        ("dotnet_runtime", "10.0.14", "min_dotnet_runtime"),
        ("windows_build", "10.0.26200", "min_windows_build"),
    ],
)
def test_below_any_floor_fails_closed(check: str, value: str, floor_key: str) -> None:
    profile = load_profiles()[PROFILE_ID]
    drifted = _environment(profile)
    drifted[check] = value

    with pytest.raises(ContractError) as excinfo:
        admit_manifest(_replace_manifest(), environment=drifted)

    assert excinfo.value.code == "CAPABILITY_PROFILE_INVALID"
    failure = next(f for f in excinfo.value.details["failures"] if f.get("check") == check)
    assert failure["allowed"] == {floor_key: profile["environment"][floor_key]}


def test_replace_v1_still_admits_only_its_15x3_topology() -> None:
    admitted = admit_manifest(_replace_manifest(columns=15, reports=3, profile=REPLACE_V1_ID))
    assert admitted["profile"]["id"] == REPLACE_V1_ID

    with pytest.raises(ContractError) as excinfo:
        admit_manifest(_replace_manifest(profile=REPLACE_V1_ID))

    assert excinfo.value.code == "CAPABILITY_PROFILE_INVALID"
    assert any(
        failure.get("limit") == "columns"
        for failure in excinfo.value.details["failures"]
    )
