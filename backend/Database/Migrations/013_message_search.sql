-- Derived, rebuildable index. Text and vectors are never stored in plaintext here.
CREATE TABLE message_search_jobs (
    message_id TEXT PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
    revision INTEGER NOT NULL DEFAULT 1
);
CREATE TABLE message_search_vectors (
    message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
    part INTEGER NOT NULL,
    model TEXT NOT NULL,
    source_hash TEXT NOT NULL,
    vector TEXT NOT NULL,
    PRIMARY KEY(message_id, part)
);
CREATE TRIGGER message_search_insert AFTER INSERT ON messages
WHEN new.content_state = 'stored' AND new.text IS NOT NULL
BEGIN
    INSERT INTO message_search_jobs(message_id) VALUES(new.id);
END;
CREATE TRIGGER message_search_update AFTER UPDATE OF text, content_state ON messages
WHEN old.text IS NOT new.text OR old.content_state IS NOT new.content_state
BEGIN
    DELETE FROM message_search_vectors WHERE message_id = new.id;
    INSERT INTO message_search_jobs(message_id)
    SELECT new.id WHERE new.content_state = 'stored' AND new.text IS NOT NULL
    ON CONFLICT(message_id) DO UPDATE SET revision = revision + 1;
    DELETE FROM message_search_jobs WHERE message_id = new.id AND new.content_state <> 'stored';
END;
INSERT INTO message_search_jobs(message_id)
SELECT id FROM messages WHERE content_state = 'stored' AND text IS NOT NULL;
