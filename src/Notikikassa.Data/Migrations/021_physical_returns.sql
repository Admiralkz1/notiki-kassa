-- A physical handover is a warehouse fact and has no money movement.
CREATE TABLE physical_returns (
    id INTEGER PRIMARY KEY,
    uid TEXT NOT NULL UNIQUE,
    refund_item_id INTEGER NOT NULL UNIQUE REFERENCES refund_items(id),
    user_id INTEGER NOT NULL REFERENCES users(id),
    reason TEXT NOT NULL CHECK(length(trim(reason)) BETWEEN 1 AND 2000),
    received_at TEXT NOT NULL
);
CREATE INDEX ix_physical_returns_user_time ON physical_returns(user_id, received_at);
