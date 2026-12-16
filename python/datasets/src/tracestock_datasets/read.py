"""Reads the workbook with every cell as text, then converts types itself and stops on any value that
does not convert. Letting the reader guess types silently dropped all 19,494 cancellations."""

from pathlib import Path

import fastexcel
import polars as pl

# Workbook header -> column name in raw.online_retail_ii.
COLUMNS = {
    "Invoice": "invoice",
    "StockCode": "stock_code",
    "Description": "description",
    "Quantity": "quantity",
    "InvoiceDate": "invoice_date",
    "Price": "price",
    "Customer ID": "customer_id",
    "Country": "country",
}
DATE_FORMAT = "%Y-%m-%d %H:%M:%S"
FIRST_DATA_ROW = 2  # row 1 is the header, as Excel numbers rows


def read_text(workbook: Path) -> pl.DataFrame:
    """All sheets as text, with the sheet name and Excel row number that make every row traceable."""
    reader = fastexcel.read_excel(workbook)
    frames = []
    for sheet_name in reader.sheet_names:
        sheet = pl.DataFrame(reader.load_sheet_by_name(sheet_name, dtypes="string").to_arrow())
        missing = set(COLUMNS) - set(sheet.columns)
        if missing:
            raise ValueError(f"Sheet {sheet_name!r} lacks columns {sorted(missing)}")
        frames.append(
            sheet.select(list(COLUMNS))
            .rename(COLUMNS)
            .with_columns(
                source_sheet=pl.lit(sheet_name),
                source_row=pl.int_range(FIRST_DATA_ROW, pl.len() + FIRST_DATA_ROW, dtype=pl.Int32),
            )
        )
    return pl.concat(frames)


def to_typed(text: pl.DataFrame) -> pl.DataFrame:
    """Typed columns; text columns stay exactly as delivered, errors included."""
    conversions = {
        "quantity": pl.col("quantity").cast(pl.Int32, strict=False),
        "invoice_date": pl.col("invoice_date").str.to_datetime(DATE_FORMAT, strict=False),
        "price": pl.col("price").cast(pl.Decimal(10, 3), strict=False),
        "customer_id": pl.col("customer_id").cast(pl.Int32, strict=False),
    }
    typed = text.with_columns(**{f"{name}_typed": expr for name, expr in conversions.items()})
    for name in conversions:
        failed = typed.filter(pl.col(name).is_not_null() & pl.col(f"{name}_typed").is_null())
        if failed.height:
            examples = failed.select("source_sheet", "source_row", name).head(5).rows()
            raise ValueError(f"{failed.height} values in {name} do not convert, e.g. {examples}")
    return typed.drop(list(conversions)).rename({f"{name}_typed": name for name in conversions})
