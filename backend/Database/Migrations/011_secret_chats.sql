CREATE TABLE secret_devices (
    id TEXT PRIMARY KEY NOT NULL,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    auth_key TEXT NOT NULL,
    signing_key TEXT NOT NULL,
    exchange_key TEXT NOT NULL
);
CREATE INDEX secret_devices_user ON secret_devices(user_id);

CREATE TABLE secret_rooms (
    id TEXT PRIMARY KEY NOT NULL,
    initiator_id TEXT NOT NULL REFERENCES secret_devices(id) ON DELETE CASCADE,
    recipient_id TEXT NOT NULL REFERENCES secret_devices(id) ON DELETE CASCADE,
    prekey TEXT,
    prekey_signature TEXT,
    initiator_confirmed INTEGER NOT NULL DEFAULT 0,
    recipient_confirmed INTEGER NOT NULL DEFAULT 0,
    CHECK (initiator_id <> recipient_id),
    UNIQUE (initiator_id, recipient_id)
);
CREATE INDEX secret_rooms_initiator ON secret_rooms(initiator_id);
CREATE INDEX secret_rooms_recipient ON secret_rooms(recipient_id);

CREATE TABLE secret_envelopes (
    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    id TEXT NOT NULL UNIQUE,
    chat_id TEXT NOT NULL REFERENCES secret_rooms(id) ON DELETE CASCADE,
    sender_device_id TEXT NOT NULL REFERENCES secret_devices(id) ON DELETE CASCADE,
    kind INTEGER NOT NULL CHECK (kind IN (0, 1)),
    ciphertext TEXT NOT NULL,
    sent_at TEXT NOT NULL
);
CREATE INDEX secret_envelopes_chat_sequence ON secret_envelopes(chat_id, sequence);
