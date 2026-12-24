ALTER TABLE secret_envelopes ADD COLUMN delivered_at TEXT;
ALTER TABLE secret_envelopes ADD COLUMN ciphertext_digest TEXT;

CREATE INDEX secret_envelopes_pending
    ON secret_envelopes(chat_id, sequence)
    WHERE delivered_at IS NULL;

CREATE INDEX secret_envelopes_retention
    ON secret_envelopes(delivered_at)
    WHERE ciphertext <> '' AND delivered_at IS NOT NULL;
