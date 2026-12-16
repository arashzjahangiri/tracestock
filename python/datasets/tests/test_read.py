from datetime import datetime
from decimal import Decimal

import pytest
import xlsxwriter

from tracestock_datasets.read import read_text, to_typed

HEADER = ["Invoice", "StockCode", "Description", "Quantity", "InvoiceDate", "Price", "Customer ID", "Country"]


def write_workbook(path, sheets):
    book = xlsxwriter.Workbook(path)
    date_format = book.add_format({"num_format": "yyyy-mm-dd hh:mm:ss"})
    for name, rows in sheets.items():
        sheet = book.add_worksheet(name)
        sheet.write_row(0, 0, HEADER)
        for r, row in enumerate(rows, start=1):
            for c, value in enumerate(row):
                if isinstance(value, datetime):
                    sheet.write_datetime(r, c, value, date_format)
                elif value is not None:
                    sheet.write(r, c, value)
    book.close()


def test_every_known_error_survives_the_read(tmp_path):
    when = datetime(2009, 12, 1, 7, 45)
    path = tmp_path / "book.xlsx"
    write_workbook(path, {
        "Year 2009-2010": [
            [489434, "85048", "GLASS BALL", 12, when, 6.95, 13085, "United Kingdom"],
            ["C489449", "22087", "PAPER BUNTING", -12, when, 2.95, 16321, "Australia"],  # cancellation
            ["A506401", "B", "Adjust bad debt", 1, when, -53594.36, None, "United Kingdom"],  # adjustment
            [489434, "47503J ", None, 6, when, 0.123, None, "United Kingdom"],  # trailing space, no customer
        ],
        "Year 2010-2011": [
            [489434, "85048", "GLASS BALL", 12, when, 6.95, 13085, "United Kingdom"],  # cross-sheet duplicate
        ],
    })  # fmt: skip

    raw = to_typed(read_text(path))

    assert raw.height == 5
    assert raw["invoice"].to_list()[:3] == ["489434", "C489449", "A506401"]
    assert raw["stock_code"].to_list()[3] == "47503J "
    assert raw["quantity"].to_list()[1] == -12
    assert raw["price"].to_list()[2] == Decimal("-53594.360")
    assert raw["price"].to_list()[3] == Decimal("0.123")
    assert raw["customer_id"].null_count() == 2
    assert raw["description"].null_count() == 1
    assert raw["invoice_date"].to_list()[0] == when
    assert raw.select("source_sheet", "source_row").rows()[3:] == [("Year 2009-2010", 5), ("Year 2010-2011", 2)]


def test_a_value_that_does_not_convert_stops_the_load(tmp_path):
    path = tmp_path / "bad.xlsx"
    write_workbook(path, {"Sheet": [[489434, "85048", "GLASS BALL", "twelve", datetime(2009, 12, 1), 6.95, 13085, "UK"]]})

    with pytest.raises(ValueError, match=r"1 values in quantity do not convert.*'Sheet', 2"):
        to_typed(read_text(path))
