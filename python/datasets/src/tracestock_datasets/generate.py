"""Seeded generator for what the dataset lacks: suppliers, lead times, opening stock and receipts.

Rules (ADR 0013):
- Demand is the dataset's real sales of product codes (five digits and optional letters, trimmed):
  positive quantities, cancellations (invoice "C...") and adjustments ("A...") left out, exact
  duplicate lines counted once, summed per day.
- Each supplier gets a mean lead time; each SKU gets one supplier and its own lead time around it.
- Opening stock covers `opening_cover_days` of the SKU's average demand in its first
  `opening_window_days`.
- Receipts follow a simple reorder rule: when stock on hand plus on order falls to the reorder
  point (recent daily demand times lead time plus safety days), order `order_cover_days` of
  demand; it arrives after the lead time, varied per order.
- History stays possible: a real sale never meets missing stock. If it would, an expedited
  receipt arrives the same day, so the generated stock is never negative.

Every random draw comes from numpy's PCG64, seeded from the seed and the SKU (or "suppliers"),
so the result does not depend on processing order. numpy may change its distributions between
versions, so uv.lock pins it and a test pins the output hash.
"""

import hashlib
import math
from datetime import date, timedelta

import numpy as np
import polars as pl

from tracestock_datasets.config import GeneratorSettings

PRODUCT_CODE = r"^\d{5}[A-Za-z]*$"
LEAD_TIME_SPREAD = 0.25  # lognormal sigma of a SKU's lead time around its supplier's mean
ORDER_LEAD_TIME_SPREAD = 0.15  # lognormal sigma of one order's lead time around the SKU's
BUSINESS_COLUMNS = ["invoice", "stock_code", "description", "quantity", "invoice_date", "price", "customer_id", "country"]


def _rng(seed: int, label: str) -> np.random.Generator:
    word = int.from_bytes(hashlib.sha256(label.encode()).digest()[:8], "little")
    return np.random.Generator(np.random.PCG64(np.random.SeedSequence([seed, word])))


def daily_demand(raw: pl.DataFrame) -> pl.DataFrame:
    invoice = pl.col("invoice")
    return (
        raw.unique(subset=BUSINESS_COLUMNS)
        .filter(~invoice.str.starts_with("C") & ~invoice.str.starts_with("A") & (pl.col("quantity") > 0))
        .with_columns(stock_code=pl.col("stock_code").str.strip_chars())
        .filter(pl.col("stock_code").str.contains(PRODUCT_CODE))
        .group_by("stock_code", day=pl.col("invoice_date").dt.date())
        .agg(pl.col("quantity").sum().cast(pl.Int64))
    )


def _suppliers(settings: GeneratorSettings) -> list[tuple[str, int]]:
    rng = _rng(settings.seed, "suppliers")
    means = rng.integers(settings.lead_time_min_days, settings.lead_time_max_days + 1, settings.supplier_count)
    return [(f"S{i + 1:02d}", int(mean)) for i, mean in enumerate(means)]


def _clip(days: float, settings: GeneratorSettings) -> int:
    return int(min(max(round(days), settings.lead_time_min_days), settings.lead_time_max_days))


def _simulate(code: str, demand: np.ndarray, start: date, suppliers: list[tuple[str, int]], settings: GeneratorSettings):
    rng = _rng(settings.seed, f"sku:{code}")
    supplier_id, supplier_mean = suppliers[int(rng.integers(len(suppliers)))]
    lead_time = _clip(supplier_mean * rng.lognormal(0.0, LEAD_TIME_SPREAD), settings)

    window = min(settings.opening_window_days, len(demand))
    opening = math.ceil(demand[:window].mean() * settings.opening_cover_days)
    cumulative = np.concatenate(([0], np.cumsum(demand)))

    on_hand, receipts, arriving = opening, [], {}
    for day in range(len(demand)):
        on_hand += arriving.pop(day, 0)
        if demand[day] > on_hand:
            shortfall = int(demand[day] - on_hand)
            receipts.append((start + timedelta(day), start + timedelta(day), shortfall, True))
            on_hand += shortfall
        on_hand -= int(demand[day])

        first = max(0, day + 1 - settings.demand_window_days)
        rate = (cumulative[day + 1] - cumulative[first]) / (day + 1 - first)
        reorder_point = math.ceil(rate * (lead_time + settings.safety_days))
        if rate > 0 and on_hand + sum(arriving.values()) <= reorder_point:
            quantity = max(1, math.ceil(rate * settings.order_cover_days))
            delay = max(1, round(lead_time * rng.lognormal(0.0, ORDER_LEAD_TIME_SPREAD)))
            arriving[day + delay] = arriving.get(day + delay, 0) + quantity
            receipts.append((start + timedelta(day), start + timedelta(day + delay), quantity, False))
    return (supplier_id, lead_time), opening, receipts


def generate(raw: pl.DataFrame, settings: GeneratorSettings) -> dict[str, pl.DataFrame]:
    demand = daily_demand(raw)
    start, end = raw["invoice_date"].min().date(), raw["invoice_date"].max().date()
    days = (end - start).days + 1
    suppliers = _suppliers(settings)

    supply, openings, receipts = [], [], []
    for (code,), rows in sorted(demand.partition_by("stock_code", as_dict=True).items()):
        series = np.zeros(days, dtype=np.int64)
        offsets = [(d - start).days for d in rows["day"]]
        np.add.at(series, offsets, rows["quantity"].to_numpy())
        (supplier_id, lead_time), opening, sku_receipts = _simulate(code, series, start, suppliers, settings)
        supply.append((code, supplier_id, lead_time))
        openings.append((code, start, opening))
        receipts.extend((code, *receipt) for receipt in sku_receipts)

    return {
        "supplier": pl.DataFrame(suppliers, schema={"supplier_id": pl.Utf8, "mean_lead_time_days": pl.Int32}, orient="row"),
        "sku_supply": pl.DataFrame(
            supply, schema={"stock_code": pl.Utf8, "supplier_id": pl.Utf8, "lead_time_days": pl.Int32}, orient="row"
        ),
        "opening_stock": pl.DataFrame(
            openings, schema={"stock_code": pl.Utf8, "as_of": pl.Date, "quantity": pl.Int64}, orient="row"
        ),
        "receipt": pl.DataFrame(
            receipts,
            schema={
                "stock_code": pl.Utf8,
                "ordered_on": pl.Date,
                "received_on": pl.Date,
                "quantity": pl.Int64,
                "expedited": pl.Boolean,
            },
            orient="row",
        ),
    }


def tables_sha256(tables: dict[str, pl.DataFrame]) -> str:
    """Hash of the tables in a fixed order and layout, so two machines can compare their output."""
    digest = hashlib.sha256()
    for name in sorted(tables):
        frame = tables[name]
        digest.update(name.encode())
        digest.update(frame.sort(frame.columns).write_csv().encode())
    return digest.hexdigest()
