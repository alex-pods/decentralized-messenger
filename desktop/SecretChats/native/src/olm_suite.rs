use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use vodozemac::{
    Curve25519PublicKey, Ed25519PublicKey, Ed25519Signature,
    olm::{Account, OlmMessage, Session, SessionConfig},
};

use crate::Result;

fn encrypt(mut session: Session, plaintext: &str) -> Result<Value> {
    let (kind, ciphertext) = session.encrypt(plaintext)?.to_parts();
    Ok(
        json!({ "session": serde_json::to_string(&session.pickle())?, "kind": kind, "ciphertext": STANDARD.encode(ciphertext) }),
    )
}

pub fn create() -> Result<Value> {
    let account = Account::new();
    Ok(json!({
        "account": serde_json::to_string(&account.pickle())?,
        "signingKey": account.ed25519_key().to_base64(),
        "exchangeKey": account.curve25519_key().to_base64()
    }))
}

pub fn prekey(account: &str, context: &str) -> Result<Value> {
    // Read the standalone pickle with the JSON deserializer so its integer map keys round-trip.
    let mut account = Account::from_pickle(serde_json::from_str(account)?);
    account.generate_one_time_keys(1);
    let prekey = account
        .one_time_keys()
        .values()
        .next()
        .ok_or("missing prekey")?
        .to_base64();
    let signature = account
        .sign(format!("{context}\n{prekey}").as_bytes())
        .to_base64();
    account.mark_keys_as_published();
    Ok(
        json!({ "account": serde_json::to_string(&account.pickle())?, "prekey": prekey, "signature": signature }),
    )
}

pub fn verify(key: &str, signature: &str, data: &str) -> Result<Value> {
    Ed25519PublicKey::from_base64(key)?
        .verify(data.as_bytes(), &Ed25519Signature::from_base64(signature)?)?;
    Ok(json!({}))
}

pub fn start(account: &str, peer: &str, prekey: &str, plaintext: &str) -> Result<Value> {
    let session = Account::from_pickle(serde_json::from_str(account)?).create_outbound_session(
        SessionConfig::version_1(),
        Curve25519PublicKey::from_base64(peer)?,
        Curve25519PublicKey::from_base64(prekey)?,
    )?;
    encrypt(session, plaintext)
}

pub fn encrypt_pickle(session: &str, plaintext: &str) -> Result<Value> {
    encrypt(
        Session::from_pickle(serde_json::from_str(session)?),
        plaintext,
    )
}

pub fn open(
    account: &str,
    session: Option<&str>,
    peer: &str,
    prekey: &str,
    kind: usize,
    data: &str,
) -> Result<Value> {
    let message = OlmMessage::from_parts(kind, &STANDARD.decode(data)?)?;
    let mut account = Account::from_pickle(serde_json::from_str(account)?);
    let (session, plaintext) = match session {
        Some(saved) => {
            let mut session = Session::from_pickle(serde_json::from_str(saved)?);
            let plaintext = session.decrypt(&message)?;
            (session, plaintext)
        }
        None => {
            let OlmMessage::PreKey(first) = message else {
                return Err("prekey message required".into());
            };
            if first.one_time_key() != Curve25519PublicKey::from_base64(prekey)? {
                return Err("unexpected one-time key".into());
            }
            let joined = account.create_inbound_session(
                SessionConfig::version_1(),
                Curve25519PublicKey::from_base64(peer)?,
                &first,
            )?;
            (joined.session, joined.plaintext)
        }
    };
    Ok(json!({
        "account": serde_json::to_string(&account.pickle())?,
        "session": serde_json::to_string(&session.pickle())?,
        "plaintext": String::from_utf8(plaintext)?,
    }))
}
