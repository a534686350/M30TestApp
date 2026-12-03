-- M30 总控制台（Cloudflare D1 版）建表脚本
-- 在 Cloudflare 控制台 → Workers & Pages → D1 → 你的库 → Console 里整段执行，
-- 或者 wrangler d1 execute m30-hub --remote --file=./schema.sql

CREATE TABLE IF NOT EXISTS station (
  id             TEXT PRIMARY KEY,   -- 站点标识（程序里的 [Station] Id）
  name           TEXT,
  version        TEXT,
  state          TEXT,               -- idle / running / paused / done / error
  plan           TEXT,
  model          TEXT,
  batch          TEXT,
  step           TEXT,
  started_at     TEXT,
  elapsed        TEXT,
  temp_point     TEXT,
  pressure_point TEXT,
  progress       REAL    DEFAULT 0,
  alarms         INTEGER DEFAULT 0,
  slot_total     INTEGER DEFAULT 0,
  slot_ok        INTEGER DEFAULT 0,
  slot_warn      INTEGER DEFAULT 0,
  slot_err       INTEGER DEFAULT 0,
  note           TEXT,
  machine        TEXT,
  updated_at     TEXT
);

-- 工位明细：程序只在明细变化时才带上来，所以这里是「有就整体替换」。
CREATE TABLE IF NOT EXISTS slot_detail (
  station_id TEXT NOT NULL,
  slot       TEXT NOT NULL,
  serial     TEXT,
  state      TEXT,
  note       TEXT,
  PRIMARY KEY (station_id, slot)
);

CREATE INDEX IF NOT EXISTS idx_slot_station ON slot_detail(station_id);

CREATE TABLE IF NOT EXISTS metric (
  station_id TEXT NOT NULL,
  name       TEXT NOT NULL,
  value      TEXT,
  lim        TEXT,
  result     TEXT,
  PRIMARY KEY (station_id, name)
);

CREATE INDEX IF NOT EXISTS idx_metric_station ON metric(station_id);
