mod olm_suite;
mod pq_suite;

use serde::Deserialize;
use serde_json::Value;
use std::{panic::catch_unwind, ptr, slice};
use zeroize::Zeroize;

const MAX_INPUT: usize = 2 * 1024 * 1024;
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

/// Each operation belongs to a cipher suite: the shared `create`/`verify`
/// identity operations, the classic `olm` suite, and the post-quantum `pq_*`
/// operations of the `pq1` suite.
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
    PqPrekey {
        account: String,
        context: String,
    },
    PqStart {
        context: String,
        peer_key: String,
        plaintext: String,
    },
    PqEncrypt {
        session: String,
        plaintext: String,
    },
    PqOpen {
        context: String,
        secret: Option<String>,
        session: Option<String>,
        kind: usize,
        data: String,
    },
}

fn run(input: &[u8]) -> Result<Value> {
    match serde_json::from_slice(input)? {
        Request::Create => olm_suite::create(),
        Request::Prekey { account, context } => olm_suite::prekey(&account, &context),
        Request::Verify {
            key,
            signature,
            data,
        } => olm_suite::verify(&key, &signature, &data),
        Request::Start {
            account,
            peer,
            prekey,
            plaintext,
        } => olm_suite::start(&account, &peer, &prekey, &plaintext),
        Request::Encrypt { session, plaintext } => olm_suite::encrypt_pickle(&session, &plaintext),
        Request::Open {
            account,
            session,
            peer,
            prekey,
            kind,
            data,
        } => olm_suite::open(&account, session.as_deref(), &peer, &prekey, kind, &data),
        Request::PqPrekey { account, context } => pq_suite::prekey(&account, &context),
        Request::PqStart {
            context,
            peer_key,
            plaintext,
        } => pq_suite::start(&context, &peer_key, &plaintext),
        Request::PqEncrypt { session, plaintext } => pq_suite::encrypt(&session, &plaintext),
        Request::PqOpen {
            context,
            secret,
            session,
            kind,
            data,
        } => pq_suite::open(&context, secret.as_deref(), session.as_deref(), kind, &data),
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn messenger_secret_version() -> u32 {
    2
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
    use serde_json::json;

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

    #[test]
    fn pq1_bootstrap_and_ratchet_roundtrip() {
        let context = "messenger-secret-pq1-v1\nserver\nchat\na\nb";
        let recipient = call(json!({"op": "create"}));
        let acceptance = call(json!({
            "op": "pq_prekey", "account": recipient["account"], "context": context,
        }));

        // Signature over the encapsulation key verifies with the identity key.
        call(json!({
            "op": "verify", "key": recipient["signingKey"], "signature": acceptance["signature"],
            "data": format!("{context}\n{}", acceptance["pqKey"].as_str().unwrap()),
        }));

        // Initiator bootstraps.
        let bootstrap = call(json!({
            "op": "pq_start", "context": context,
            "peer_key": acceptance["pqKey"], "plaintext": "hello pq",
        }));
        let mut initiator_session = bootstrap["session"].clone();

        // Recipient opens the bootstrap with its decapsulation key.
        let opened = call(json!({
            "op": "pq_open", "context": context, "secret": acceptance["secret"],
            "session": null, "kind": 0, "data": bootstrap["data"],
        }));
        assert_eq!(opened["plaintext"], "hello pq");
        let mut recipient_session = opened["session"].clone();

        // Messages flow in both directions, advancing both chains.
        for round in 0..3 {
            let text = format!("i2r {round}");
            let sent = call(json!({
                "op": "pq_encrypt", "session": initiator_session, "plaintext": text,
            }));
            initiator_session = sent["session"].clone();
            let received = call(json!({
                "op": "pq_open", "context": context, "secret": null,
                "session": recipient_session, "kind": 1, "data": sent["data"],
            }));
            assert_eq!(received["plaintext"], text);
            recipient_session = received["session"].clone();

            let text = format!("r2i {round}");
            let sent = call(json!({
                "op": "pq_encrypt", "session": recipient_session, "plaintext": text,
            }));
            recipient_session = sent["session"].clone();
            let received = call(json!({
                "op": "pq_open", "context": context, "secret": null,
                "session": initiator_session, "kind": 1, "data": sent["data"],
            }));
            assert_eq!(received["plaintext"], text);
            initiator_session = received["session"].clone();
        }
    }

    #[test]
    fn pq1_rejects_wrong_key_tampering_and_replay() {
        let context = "ctx";
        let recipient = call(json!({"op": "create"}));
        let acceptance = call(json!({
            "op": "pq_prekey", "account": recipient["account"], "context": context,
        }));
        let other = call(json!({
            "op": "pq_prekey", "account": acceptance["account"], "context": context,
        }));
        let bootstrap = call(json!({
            "op": "pq_start", "context": context,
            "peer_key": acceptance["pqKey"], "plaintext": "secret",
        }));

        // A different decapsulation key cannot open the bootstrap.
        assert!(
            run(&serde_json::to_vec(&json!({
                "op": "pq_open", "context": context, "secret": other["secret"],
                "session": null, "kind": 0, "data": bootstrap["data"],
            }))
            .unwrap())
            .is_err()
        );

        // Tampered ciphertext fails authentication.
        let mut raw = base64::Engine::decode(
            &base64::engine::general_purpose::STANDARD,
            bootstrap["data"].as_str().unwrap(),
        )
        .unwrap();
        let last = raw.len() - 1;
        raw[last] ^= 1;
        assert!(
            run(&serde_json::to_vec(&json!({
                "op": "pq_open", "context": context, "secret": acceptance["secret"],
                "session": null, "kind": 0, "data": base64::Engine::encode(
                    &base64::engine::general_purpose::STANDARD, &raw),
            }))
            .unwrap())
            .is_err()
        );

        // A consumed chain step cannot be replayed.
        let opened = call(json!({
            "op": "pq_open", "context": context, "secret": acceptance["secret"],
            "session": null, "kind": 0, "data": bootstrap["data"],
        }));
        let sent = call(json!({
            "op": "pq_encrypt", "session": bootstrap["session"], "plaintext": "once",
        }));
        let first = call(json!({
            "op": "pq_open", "context": context, "secret": null,
            "session": opened["session"], "kind": 1, "data": sent["data"],
        }));
        assert_eq!(first["plaintext"], "once");
        assert!(
            run(&serde_json::to_vec(&json!({
                "op": "pq_open", "context": context, "secret": null,
                "session": first["session"], "kind": 1, "data": sent["data"],
            }))
            .unwrap())
            .is_err()
        );
    }
}
