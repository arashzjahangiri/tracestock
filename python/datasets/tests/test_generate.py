from datetime import datetime, timedelta
from decimal import Decimal

import numpy as np
import polars as pl
import pytest

from tracestock_datasets.config import GeneratorSettings
from tracestock_datasets.generate import daily_demand, generate, tables_sha256

SETTINGS = GeneratorSettings(
    seed=20091201,
    supplier_count=5,
    lead_time_min_days=5,
    lead_time_max_days=30,
    opening_window_days=56,
    opening_cover_days=30,
    demand_window_days=28,
    safety_days=7,
    order_cover_days=30,
)
START = datetime(2009, 12, 1, 9, 0)


def sales(rows):
    return pl.DataFrame(
        rows,
        schema={
            "invoice": pl.Utf8, "stock_code": pl.Utf8, "description": pl.Utf8, "quantity": pl.Int32,
            "invoice_date": pl.Datetime, "price": pl.Decimal(10, 3), "customer_id": pl.Int32, "country": pl.Utf8,
        },
        orient="row",
    )  # fmt: skip


@pytest.fixture(scope="module")
def raw():
    rng = np.random.default_rng(7)  # only shapes the test input
    rows = []
    for code, mean in [("85048", 6.0), ("79323P", 2.0), ("22087", 0.4)]:
        for day in range(150):
            quantity = int(rng.poisson(mean))
            if quantity:
                rows.append((f"{489000 + day}", code, "ITEM", quantity, START + timedelta(day), Decimal("1.250"), 13085, "UK"))
    return sales(rows)


def test_same_seed_gives_the_same_tables(raw):
    assert tables_sha256(generate(raw, SETTINGS)) == tables_sha256(generate(raw, SETTINGS))


def test_another_seed_gives_other_tables(raw):
    other = GeneratorSettings(**{**SETTINGS.as_dict(), "seed": 1})
    assert tables_sha256(generate(raw, SETTINGS)) != tables_sha256(generate(raw, other))


def test_output_is_pinned(raw):
    # Changes only with a generator rule or a numpy upgrade; both must update this hash on purpose.
    assert tables_sha256(generate(raw, SETTINGS)) == "3ffcf0e29dc3b23c35a939b7c82e8a31a356c57d1f86a0b1cd65550ff4e48e54"


def test_stock_never_goes_negative(raw):
    tables = generate(raw, SETTINGS)
    demand = daily_demand(raw)
    for code, opening in tables["opening_stock"].select("stock_code", "quantity").rows():
        received = tables["receipt"].filter(pl.col("stock_code") == code).group_by("received_on").agg(pl.col("quantity").sum())
        flows = (
            demand.filter(pl.col("stock_code") == code)
            .select(pl.col("day"), -pl.col("quantity"))
            .vstack(received.rename({"received_on": "day"}))
            .group_by("day").agg(pl.col("quantity").sum()).sort("day")
        )  # fmt: skip
        assert (opening + flows["quantity"].cum_sum()).min() >= 0, code


def test_demand_ignores_cancellations_adjustments_duplicates_and_non_products():
    day = START
    raw = sales([
        ("489434", "85048", "A", 5, day, Decimal("1"), 1, "UK"),
        ("489434", "85048", "A", 5, day, Decimal("1"), 1, "UK"),  # exact duplicate, counted once
        ("C489449", "85048", "A", -2, day, Decimal("1"), 1, "UK"),  # cancellation
        ("A506401", "85048", "A", 1, day, Decimal("1"), None, "UK"),  # adjustment
        ("489435", "POST", "Postage", 1, day, Decimal("1"), 1, "UK"),  # not a product
        ("489436", "85048 ", "A", 3, day, Decimal("1"), 1, "UK"),  # trailing space joins its product
    ])  # fmt: skip
    assert daily_demand(raw).rows() == [("85048", day.date(), 8)]
