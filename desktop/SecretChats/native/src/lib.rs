use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{panic::catch_unwind, ptr, slice};
use vodozemac::{
    Curve25519PublicKey, Ed25519PublicKey, Ed25519Signature,
    olm::{Account, OlmMessage, Session, SessionConfig},
};
use zeroize::Zeroize;

const MAX_INPUT: usize = 2 * 1024 * 1024;
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
enum Request {
    Create,
    Prekey {
        account: String,
        context: String,
    },
    Verify {
        key: String,
        signature: String,
        data: String,
    },
    Start {
        account: String,
        peer: String,
        prekey: String,
        plaintext: String,
    },
    Encrypt {
        session: String,
        plaintext: String,
    },
    Open {
        account: String,
        session: Option<String>,
        peer: String,
        prekey: String,
        kind: usize,
        data: String,
    },
}

fn encrypt(mut session: Session, plaintext: &str) -> Result<Value> {
    let (kind, ciphertext) = session.encrypt(plaintext)?.to_parts();
    Ok(
        json!({ "session": serde_json::to_string(&session.pickle())?, "kind": kind, "ciphertext": STANDARD.encode(ciphertext) }),
    )
}

fn run(input: &[u8]) -> Result<Value> {
    match serde_json::from_slice(input)? {
        Request::Create => {
            let account = Account::new();
            Ok(json!({
                "account": serde_json::to_string(&account.pickle())?,
                "signingKey": account.ed25519_key().to_base64(),
                "exchangeKey": account.curve25519_key().to_base64()
            }))
        }
        Request::Prekey { account, context } => {
            // Read the standalone pickle with the JSON deserializer so its integer map keys round-trip.
            let mut account = Account::from_pickle(serde_json::from_str(&account)?);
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
        Request::Verify {
            key,
            signature,
            data,
        } => {
            Ed25519PublicKey::from_base64(&key)?
                .verify(data.as_bytes(), &Ed25519Signature::from_base64(&signature)?)?;
            Ok(json!({}))
        }
        Request::Start {
            account,
            peer,
            prekey,
            plaintext,
        } => {
            let session = Account::from_pickle(serde_json::from_str(&account)?)
                .create_outbound_session(
                    SessionConfig::version_1(),
                    Curve25519PublicKey::from_base64(&peer)?,
                    Curve25519PublicKey::from_base64(&prekey)?,
                )?;
            encrypt(session, &plaintext)
        }
        Request::Encrypt { session, plaintext } => encrypt(
            Session::from_pickle(serde_json::from_str(&session)?),
            &plaintext,
        ),
        Request::Open {
            account,
            session,
            peer,
            prekey,
            kind,
            data,
        } => {
            let message = OlmMessage::from_parts(kind, &STANDARD.decode(&data)?)?;
            let mut account = Account::from_pickle(serde_json::from_str(&account)?);
            let (session, plaintext) = match session {
                Some(saved) => {
                    let mut session = Session::from_pickle(serde_json::from_str(&saved)?);
                    let plaintext = session.decrypt(&message)?;
                    (session, plaintext)
                }
                None => {
                    let OlmMessage::PreKey(first) = message else {
                        return Err("prekey message required".into());
                    };
                    if first.one_time_key() != Curve25519PublicKey::from_base64(&prekey)? {
                        return Err("unexpected one-time key".into());
                    }
                    let joined = account.create_inbound_session(
                        SessionConfig::version_1(),
                        Curve25519PublicKey::from_base64(&peer)?,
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
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn messenger_secret_version() -> u32 {
    1
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn messenger_secret_run(
    input: *const u8,
    len: usize,
    output_len: *mut usize,
) -> *mut u8 {
    if input.is_null() || output_len.is_null() || len == 0 || len > MAX_INPUT {
        return ptr::null_mut();
    }
    let bytes = unsafe { slice::from_raw_parts(input, len) };
    match catch_unwind(|| run(bytes).and_then(|value| Ok(serde_json::to_vec(&value)?))) {
        Ok(Ok(reply)) => {
            let mut reply = reply.into_boxed_slice();
            unsafe { *output_len = reply.len() };
            let pointer = reply.as_mut_ptr();
            std::mem::forget(reply);
            pointer
        }
        _ => ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn messenger_secret_free(output: *mut u8, len: usize) {
    let mut buffer = unsafe { Box::from_raw(ptr::slice_from_raw_parts_mut(output, len)) };
    buffer.as_mut().zeroize();
}

#[cfg(test)]
mod tests {
    use super::*;

    fn call(request: Value) -> Value {
        run(&serde_json::to_vec(&request).unwrap()).unwrap()
    }

    #[test]
    fn opens_serialized_bootstrap_only_with_its_recipient_and_prekey() {
        let initiator = call(json!({"op": "create"}));
        let recipient = call(json!({"op": "create"}));
        let other = call(json!({"op": "create"}));
        let acceptance = call(json!({
            "op": "prekey", "account": recipient["account"], "context": "first chat",
        }));
        let other_acceptance = call(json!({
            "op": "prekey", "account": acceptance["account"], "context": "second chat",
        }));
        let packet = call(json!({
            "op": "start", "account": initiator["account"], "peer": recipient["exchangeKey"],
            "prekey": acceptance["prekey"], "plaintext": "bootstrap",
        }));
        let mut open = json!({
            "op": "open", "account": other_acceptance["account"], "session": null,
            "peer": initiator["exchangeKey"], "prekey": acceptance["prekey"],
            "kind": packet["kind"], "data": packet["ciphertext"],
        });
        assert_eq!(call(open.clone())["plaintext"], "bootstrap");
        open["prekey"] = other_acceptance["prekey"].clone();
        assert!(run(&serde_json::to_vec(&open).unwrap()).is_err());
        open["prekey"] = acceptance["prekey"].clone();
        open["account"] = other["account"].clone();
        assert!(run(&serde_json::to_vec(&open).unwrap()).is_err());
    }
}
