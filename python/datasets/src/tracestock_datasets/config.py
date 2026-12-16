"""Settings, read from environment variables that the Job manifest sets. None has a default here."""

import os
from dataclasses import asdict, dataclass
from pathlib import Path


@dataclass(frozen=True)
class GeneratorSettings:
    seed: int
    supplier_count: int
    lead_time_min_days: int
    lead_time_max_days: int
    opening_window_days: int
    opening_cover_days: int
    demand_window_days: int
    safety_days: int
    order_cover_days: int

    def as_dict(self) -> dict[str, int]:
        return asdict(self)


@dataclass(frozen=True)
class Settings:
    dataset_url: str
    dataset_sha256: str
    cache_dir: Path
    database_url: str
    expected_tables_sha256: str | None
    generator: GeneratorSettings


def _required(name: str) -> str:
    value = os.environ.get(name, "").strip()
    if not value:
        raise SystemExit(f"Missing required setting {name}")
    return value


def _int(name: str) -> int:
    return int(_required(name))


def from_env() -> Settings:
    return Settings(
        dataset_url=_required("F1_DATASET_URL"),
        dataset_sha256=_required("F1_DATASET_SHA256").lower(),
        cache_dir=Path(_required("F1_CACHE_DIR")),
        database_url=_required("DATABASE_URL"),
        expected_tables_sha256=os.environ.get("F1_EXPECTED_TABLES_SHA256", "").strip().lower() or None,
        generator=GeneratorSettings(
            seed=_int("F1_SEED"),
            supplier_count=_int("F1_SUPPLIER_COUNT"),
            lead_time_min_days=_int("F1_LEAD_TIME_MIN_DAYS"),
            lead_time_max_days=_int("F1_LEAD_TIME_MAX_DAYS"),
            opening_window_days=_int("F1_OPENING_WINDOW_DAYS"),
            opening_cover_days=_int("F1_OPENING_COVER_DAYS"),
            demand_window_days=_int("F1_DEMAND_WINDOW_DAYS"),
            safety_days=_int("F1_SAFETY_DAYS"),
            order_cover_days=_int("F1_ORDER_COVER_DAYS"),
        ),
    )
