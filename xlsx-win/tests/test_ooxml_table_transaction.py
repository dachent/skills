from __future__ import annotations

import csv
import io
import json
import zipfile
from types import SimpleNamespace

from lxml import etree

from control_plane import ooxml_table_transaction as transaction
from control_plane.ooxml_table_transaction import MAIN, _write_element, preflight_package, rewrite_intermediate_package
from control_plane.table_sidecar import inspect_sidecar, load_sidecar_schema
from test_capabilities import _production_append


def _package(path, *, collision: bool = False) -> None:
    parts = {
        "[Content_Types].xml": """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>""",
        "xl/workbook.xml": """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Data" sheetId="1" r:id="rSheet"/></sheets><pivotCaches><pivotCache cacheId="1" r:id="rCache"/></pivotCaches></workbook>""",
        "xl/_rels/workbook.xml.rels": """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rSheet" Target="worksheets/sheet1.xml"/><Relationship Id="rCache" Target="pivotCache/pivotCacheDefinition1.xml"/></Relationships>""",
        "xl/worksheets/_rels/sheet1.xml.rels": """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rTable" Target="../tables/table1.xml"/></Relationships>""",
        "xl/tables/table1.xml": """<table xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" id="1" name="Data" displayName="Data" ref="B3:P195936" totalsRowShown="0"><autoFilter ref="B3:P195936"/><sortState ref="B4:P195936"><sortCondition ref="B4:B195936" descending="1"/></sortState><tableColumns count="15">%s</tableColumns></table>""" % "".join(
            f'<tableColumn id="{i}" name="{name}">{"<calculatedColumnFormula>1</calculatedColumnFormula>" if name.startswith("Calculated") else ""}</tableColumn>'
            for i, name in enumerate(["FileName", "CalculatedA", *[f"Value{i}" for i in range(2, 14)], "CalculatedB"], start=1)
        ),
        "xl/pivotCache/pivotCacheDefinition1.xml": """<pivotCacheDefinition xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><cacheSource type="worksheet"><worksheetSource name="Data"/></cacheSource></pivotCacheDefinition>""",
        "xl/pivotTables/pivotTable1.xml": """<pivotTableDefinition xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" cacheId="1"/>""",
        "xl/pivotTables/pivotTable2.xml": """<pivotTableDefinition xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" cacheId="1"/>""",
        "xl/pivotTables/pivotTable3.xml": """<pivotTableDefinition xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" cacheId="1"/>""",
        "xl/styles.xml": "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"/>",
    }
    cells = "".join(f'<c r="{chr(66+i)}4" s="1"><v>{i}</v></c>' for i in range(15))
    if collision:
        cells += '<c r="B195937"><v>collision</v></c>'
    parts["xl/worksheets/sheet1.xml"] = f"""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><dimension ref="B3:P195936"/><sheetData><row r="3"/><row r="4">{cells}</row></sheetData><tableParts count="1"><tablePart r:id="rTable"/></tableParts></worksheet>"""
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED, allowZip64=True) as package:
        for name, data in parts.items():
            package.writestr(name, data)


def _sidecar(tmp_path):
    manifest = _production_append()
    operation = manifest["steps"][0]
    operation["table"].update(existing_body_rows=195933, final_body_rows=195935)
    operation["source"].update(row_count=2)
    names = [column["name"] for column in operation["table"]["columns"]]
    schema = {
        "schema_version": "1.0", "encoding": "utf-8", "delimiter": ",", "quotechar": '"', "has_header": True, "date_system": "1900",
        "columns": [
            {"id": i, "name": column["name"], "role": column["role"], "logical_type": column["logical_type"], "storage_type": ("number" if column["logical_type"] in {"number", "datetime"} else "inline_string"), "number_format": ("m/d/yyyy" if column["logical_type"] == "datetime" else None)}
            for i, column in enumerate(operation["table"]["columns"], start=1)
        ],
    }
    schema_path = tmp_path / "rows.schema.json"
    csv_path = tmp_path / "rows.csv"
    schema_path.write_text(json.dumps(schema), encoding="utf-8")
    with csv_path.open("w", encoding="utf-8", newline="") as stream:
        writer = csv.writer(stream, lineterminator="\n")
        writer.writerow(names)
        for row in range(2):
            writer.writerow([f"=safe{row}" if column["role"] == "writable" else "" for column in operation["table"]["columns"]])
    stats = inspect_sidecar(csv_path, schema_path, scratch_dir=tmp_path)
    operation["source"].update(stats.to_dict(), path=str(csv_path), schema_path=str(schema_path))
    return operation, load_sidecar_schema(schema_path)


def test_streaming_rewrite_changes_only_target_sheet_and_emits_no_formula(tmp_path) -> None:
    workbook = tmp_path / "seed.xlsx"
    output = tmp_path / "intermediate.xlsx"
    _package(workbook)
    operation, schema = _sidecar(tmp_path)
    preflight = preflight_package(workbook, operation, schema)
    progress = []
    manifest = rewrite_intermediate_package(
        workbook,
        output,
        operation,
        schema,
        preflight,
        row_progress=lambda done, total: progress.append((done, total)),
    )
    assert progress == [(1, 2), (2, 2)]
    assert manifest["changed_parts"] == ["xl/tables/table1.xml", "xl/worksheets/sheet1.xml"]
    with zipfile.ZipFile(output) as package:
        sheet = etree.fromstring(package.read("xl/worksheets/sheet1.xml"))
        first = sheet.find(f".//{{{MAIN}}}c[@r='B195937']")
        assert first is not None
        assert first.get("t") == "inlineStr"
        assert first.find(f"{{{MAIN}}}f") is None
        assert first.findtext(f"{{{MAIN}}}is/{{{MAIN}}}t") == "=safe0"
        table = etree.fromstring(package.read("xl/tables/table1.xml"))
        assert table.get("ref") == "B3:P195938"
        assert table.find(f"{{{MAIN}}}autoFilter").get("ref") == "B3:P195938"
        sort_state = table.find(f"{{{MAIN}}}sortState")
        assert sort_state is not None
        assert sort_state.get("ref") == "B4:P195938"
        assert sort_state.find(f"{{{MAIN}}}sortCondition").get("ref") == "B4:B195938"


def test_growth_collision_rejects_before_rewrite(tmp_path) -> None:
    workbook = tmp_path / "seed.xlsx"
    _package(workbook, collision=True)
    operation, schema = _sidecar(tmp_path)
    try:
        preflight_package(workbook, operation, schema)
    except Exception as exc:
        assert getattr(exc, "code", None) == "PACKAGE_PREFLIGHT_INVALID"
    else:
        raise AssertionError("collision was admitted")


def test_empty_text_cell_writes_no_element() -> None:
    from control_plane.ooxml_table_transaction import _new_cell
    from control_plane.table_sidecar import TypedCell

    def cell(normalized, ooxml_value):
        return TypedCell(
            column_id=1, name="A", role="writable", logical_type="text",
            storage_type="inline_string", number_format=None,
            normalized=normalized, ooxml_value=ooxml_value,
        )

    assert _new_cell(cell(None, None), 1, 2, None) is None
    element = _new_cell(cell("x", "x"), 1, 2, None)
    assert element is not None
    assert element.get("t") == "inlineStr"


def test_rewrite_declares_each_namespace_once(tmp_path) -> None:
    """WKFINOPS-1088: repeating the root declarations on every row multiplied Excel's open time on large sheets."""
    workbook = tmp_path / "seed.xlsx"
    output = tmp_path / "intermediate.xlsx"
    _package(workbook)
    operation, schema = _sidecar(tmp_path)
    rewrite_intermediate_package(workbook, output, operation, schema, preflight_package(workbook, operation, schema))
    with zipfile.ZipFile(output) as package:
        raw = package.read("xl/worksheets/sheet1.xml")
    root = etree.fromstring(raw)
    rows = raw[raw.index(b"<sheetData"):raw.index(b"</sheetData>")]
    assert b"<row " in rows
    assert b"xmlns" not in rows  # neither carried-forward nor generated rows re-declare a namespace
    assert raw.count(b"xmlns") == len(root.nsmap)
    assert b"ns0:" not in raw


def test_write_element_keeps_names_text_and_local_prefixes() -> None:
    source = (
        b'<worksheet xmlns="urn:main" xmlns:x14ac="urn:ac" xmlns:mc="urn:mc" mc:Ignorable="x14ac">'
        b'<sheetData><row r="1" x14ac:dyDescent="0.2"><c r="A1" t="inlineStr"><is>'
        b'<t xml:space="preserve"> a &amp; &lt;b&gt; "q" &#13;&#10;&#9;end </t></is></c><!--note--><c r="B1" s="3"/></row></sheetData>'
        b'<extLst note="x&#10;y&#9;z&#13;"><ext xmlns:x14="urn:x14" uri="{1}"><mc:Choice Requires="x14"/>tail'
        b'<x14:foo x14:a="1"/></ext></extLst></worksheet>'
    )
    root = etree.fromstring(source)
    stream = io.BytesIO()
    with etree.xmlfile(stream, encoding="UTF-8") as output:
        with output.element(root.tag, dict(root.attrib), nsmap=root.nsmap):
            for child in root:
                _write_element(output, child, root.nsmap)
    written = stream.getvalue()

    def shape(node):
        if not isinstance(node.tag, str):
            return ("comment", node.text)
        return (node.tag, node.prefix, dict(node.attrib), node.text or "", node.tail or "", node.nsmap,
                [shape(child) for child in node])

    assert shape(etree.fromstring(written)) == shape(root)
    assert written.count(b"xmlns") == 4  # three on the root, one where the source declares x14


def test_rows_keep_their_meaning_when_sheetdata_rebinds_a_prefix(tmp_path, monkeypatch) -> None:
    source = (
        f'<worksheet xmlns="{MAIN}" xmlns:a="urn:one"><sheetData xmlns:a="urn:two">'
        '<row r="1" xmlns:a="urn:one" a:flag="row"/><row r="2" a:flag="sheetData"/></sheetData></worksheet>'
    ).encode()
    monkeypatch.setattr(transaction, "iter_typed_rows", lambda *_: iter(()))
    preflight = SimpleNamespace(body_start_row=10, final_body_end_row=9, old_body_end_row=9, last_column=1)
    operation = {"type": "replace_table_data", "source": {"path": "", "row_count": 0}}
    written = tmp_path / "sheet.xml"
    transaction._rewrite_sheet(io.BytesIO(source), written, operation, {}, preflight)

    def rows(xml):
        return [dict(row.attrib) for row in etree.fromstring(xml).iter(f"{{{MAIN}}}row")]

    assert rows(written.read_bytes()) == rows(source)
