-- =============================================================================
-- Apache Doris 4.0 推荐分层建表与异步物化视图模板（配合 LetheWake 使用）
-- =============================================================================

-- 1. 千万级事实基表（ODS 层）：Unique Key (Merge-on-Write) + 按不可变创建时间自动按天分区
CREATE TABLE IF NOT EXISTS ods_mfg.ods_mes_work_order (
    ORDER_ID     BIGINT        NOT NULL,
    CREATE_TIME  DATETIME      NOT NULL,
    UPDATE_TIME  DATETIME,
    PRODUCT_ID   BIGINT,
    LINE_ID      BIGINT,
    QTY          DECIMAL(18, 4),
    STATUS       VARCHAR(32)
)
UNIQUE KEY(ORDER_ID, CREATE_TIME)
AUTO PARTITION BY RANGE (date_trunc(`CREATE_TIME`, 'day')) ()
DISTRIBUTED BY HASH(ORDER_ID) BUCKETS AUTO
PROPERTIES (
    "enable_unique_key_merge_on_write" = "true"
);

-- 2. 小型维度基表（ODS 层）：Unique Key 不分区
CREATE TABLE IF NOT EXISTS ods_mfg.ods_mes_product (
    PRODUCT_ID    BIGINT       NOT NULL,
    PRODUCT_NAME  VARCHAR(128),
    SPEC_CODE     VARCHAR(64),
    UPDATE_TIME   DATETIME
)
UNIQUE KEY(PRODUCT_ID)
DISTRIBUTED BY HASH(PRODUCT_ID) BUCKETS AUTO
PROPERTIES (
    "enable_unique_key_merge_on_write" = "true"
);

-- 3. 业务宽表（DWS 层）：异步物化视图，绑定事实表分区，支持分区级自动增量刷新
--    由 LetheWake 在增量/自愈写入完成后自动执行：
--    REFRESH MATERIALIZED VIEW ods_mfg.dws_mes_order_wide AUTO;
CREATE MATERIALIZED VIEW IF NOT EXISTS ods_mfg.dws_mes_order_wide
BUILD IMMEDIATE
REFRESH AUTO ON MANUAL
PARTITION BY (CREATE_DAY)
DISTRIBUTED BY HASH(ORDER_ID) BUCKETS AUTO
PROPERTIES (
    "grace_period" = "60"
)
AS
SELECT
    date_trunc(o.CREATE_TIME, 'day') AS CREATE_DAY,
    o.ORDER_ID,
    o.CREATE_TIME,
    o.UPDATE_TIME,
    o.PRODUCT_ID,
    o.LINE_ID,
    o.QTY,
    o.STATUS,
    p.PRODUCT_NAME,
    p.SPEC_CODE
FROM ods_mfg.ods_mes_work_order o
LEFT JOIN ods_mfg.ods_mes_product p
  ON o.PRODUCT_ID = p.PRODUCT_ID;
