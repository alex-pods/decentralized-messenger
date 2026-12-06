//! Post-quantum suite `pq1`: ML-KEM-768 session establishment plus a
//! symmetric HKDF-SHA256 ratchet with ChaCha20-Poly1305 message encryption.
//! The whole key chain depends only on the ML-KEM shared secret and symmetric
//! primitives, so recorded traffic stays safe against future quantum attacks.
//! Unlike Olm there are no Diffie-Hellman steps, hence no self-healing.

use base64::{Engine as _, engine::general_purpose::STANDARD};
use chacha20poly1305::{
    ChaCha20Poly1305, Key, Nonce,
    aead::{Aead, KeyInit, Payload},
};
use hkdf::Hkdf;
use ml_kem::{
    Ciphertext, Encoded, EncodedSizeUser, KemCore, MlKem768,
    kem::{Decapsulate, Encapsulate},
};
use rand_core::OsRng;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::Sha256;
use vodozemac::olm::Account;
use zeroize::Zeroize;

use crate::Result;

const KEM_CIPHERTEXT: usize = 1088; // ML-KEM-768
const NONCE: usize = 12;
const TAG: usize = 16;
const KEY: usize = 32;

/// Both directional chain keys of one endpoint. Serialized as the opaque
/// session blob the client stores in its vault.
#[derive(Serialize, Deserialize)]
struct PqSession {
    send: String,
    recv: String,
}

type KemPublic = <MlKem768 as KemCore>::EncapsulationKey;
type KemSecret = <MlKem768 as KemCore>::DecapsulationKey;

fn b64(bytes: &[u8]) -> String {
    STANDARD.encode(bytes)
}

fn unb64(value: &str) -> Result<Vec<u8>> {
    Ok(STANDARD.decode(value)?)
}

fn kem_public(bytes: &[u8]) -> Result<KemPublic> {
    let encoded: Encoded<KemPublic> = bytes.try_into().map_err(|_| "bad encapsulation key")?;
    Ok(KemPublic::from_bytes(&encoded))
}

fn kem_secret(bytes: &[u8]) -> Result<KemSecret> {
    let encoded: Encoded<KemSecret> = bytes.try_into().map_err(|_| "bad decapsulation key")?;
    Ok(KemSecret::from_bytes(&encoded))
}

/// `root = HKDF(ss, salt = context)` expanded with a fixed label. The context
/// binds the session to the server, the chat and both devices.
fn derive_root(shared: &[u8], context: &str) -> Result<[u8; KEY]> {
    let mut root = [0u8; KEY];
    Hkdf::<Sha256>::new(Some(context.as_bytes()), shared)
        .expand(b"messenger-pq1-root", &mut root)
        .map_err(|_| "hkdf expand failed")?;
    Ok(root)
}

fn expand(root: &[u8], label: &[u8]) -> [u8; KEY] {
    let mut out = [0u8; KEY];
    Hkdf::<Sha256>::from_prk(root)
        .expect("32-byte prk")
        .expand(label, &mut out)
        .expect("32-byte output");
    out
}

/// Advances one ratchet step: old chain key in, next chain key and the
/// message key out. The caller must discard the old chain key.
fn ratchet(chain: &[u8]) -> ([u8; KEY], [u8; KEY]) {
    let mut pair = [0u8; 2 * KEY];
    Hkdf::<Sha256>::from_prk(chain)
        .expect("32-byte prk")
        .expand(b"messenger-pq1-chain", &mut pair)
        .expect("64-byte output");
    let next = pair[..KEY].try_into().expect("32 bytes");
    let message = pair[KEY..].try_into().expect("32 bytes");
    pair.zeroize();
    (next, message)
}

fn seal(message_key: &[u8], context: &str, plaintext: &str) -> Result<Vec<u8>> {
    let cipher = ChaCha20Poly1305::new(Key::from_slice(message_key));
    let mut nonce = [0u8; NONCE];
    rand_core::RngCore::fill_bytes(&mut OsRng, &mut nonce);
    let sealed = cipher
        .encrypt(
            Nonce::from_slice(&nonce),
            Payload {
                msg: plaintext.as_bytes(),
                aad: context.as_bytes(),
            },
        )
        .map_err(|_| "encryption failed")?;
    let mut out = nonce.to_vec();
    out.extend(sealed);
    Ok(out)
}

fn unseal(message_key: &[u8], context: &str, data: &[u8]) -> Result<String> {
    if data.len() < NONCE + TAG {
        return Err("ciphertext too short".into());
    }
    let (nonce, sealed) = data.split_at(NONCE);
    let cipher = ChaCha20Poly1305::new(Key::from_slice(message_key));
    let plaintext = cipher
        .decrypt(
            Nonce::from_slice(nonce),
            Payload {
                msg: sealed,
                aad: context.as_bytes(),
            },
        )
        .map_err(|_| "decryption failed")?;
    Ok(String::from_utf8(plaintext)?)
}

/// Generates a fresh ML-KEM key pair for one room and signs the
/// encapsulation key with the device's Ed25519 identity.
pub fn prekey(account: &str, context: &str) -> Result<Value> {
    let account = Account::from_pickle(serde_json::from_str(account)?);
    let (secret, public) = MlKem768::generate(&mut OsRng);
    let pqkey = b64(&public.as_bytes());
    let signature = account
        .sign(format!("{context}\n{pqkey}").as_bytes())
        .to_base64();
    Ok(json!({
        "account": serde_json::to_string(&account.pickle())?,
        "pqKey": pqkey,
        "secret": b64(&secret.as_bytes()),
        "signature": signature,
    }))
}

/// Initiator side: encapsulates to the peer's signed encapsulation key,
/// seals the bootstrap payload and returns the initial session state.
pub fn start(context: &str, peer_key: &str, plaintext: &str) -> Result<Value> {
    let public = kem_public(&unb64(peer_key)?)?;
    let (kem_ciphertext, mut shared) = public
        .encapsulate(&mut OsRng)
        .map_err(|_| "encapsulation failed")?;
    let mut root = derive_root(&shared, context)?;
    shared.zeroize();
    let (mut send, recv, mut bootstrap) = split_root(&root);
    root.zeroize();
    let sealed = seal(&bootstrap, context, plaintext)?;
    bootstrap.zeroize();
    let mut data = kem_ciphertext.to_vec();
    data.extend(sealed);
    let session = PqSession {
        send: b64(&send),
        recv: b64(&recv),
    };
    send.zeroize();
    Ok(json!({ "session": serde_json::to_string(&session)?, "data": b64(&data) }))
}

/// Encrypts one message, advancing the send chain.
pub fn encrypt(session: &str, plaintext: &str) -> Result<Value> {
    let mut session: PqSession = serde_json::from_str(session)?;
    let mut chain = unb64(&session.send)?;
    let (mut next, mut message_key) = ratchet(&chain);
    chain.zeroize();
    let data = seal(&message_key, "", plaintext)?;
    message_key.zeroize();
    session.send = b64(&next);
    next.zeroize();
    Ok(json!({ "session": serde_json::to_string(&session)?, "data": b64(&data) }))
}

/// Decrypts one packet. Without a saved session this is the bootstrap:
/// `secret` is the stored ML-KEM decapsulation key of the accept step and
/// `data` starts with the KEM ciphertext.
pub fn open(
    context: &str,
    secret: Option<&str>,
    session: Option<&str>,
    kind: usize,
    data: &str,
) -> Result<Value> {
    let raw = unb64(data)?;
    match session {
        Some(saved) => {
            if kind != 1 {
                return Err("message packet expected".into());
            }
            let mut session: PqSession = serde_json::from_str(saved)?;
            let mut chain = unb64(&session.recv)?;
            let (mut next, mut message_key) = ratchet(&chain);
            chain.zeroize();
            let plaintext = unseal(&message_key, "", &raw)?;
            message_key.zeroize();
            session.recv = b64(&next);
            next.zeroize();
            Ok(json!({ "session": serde_json::to_string(&session)?, "plaintext": plaintext }))
        }
        None => {
            if kind != 0 {
                return Err("bootstrap packet expected".into());
            }
            let secret = secret.ok_or("missing decapsulation key")?;
            if raw.len() < KEM_CIPHERTEXT + NONCE + TAG {
                return Err("bootstrap packet too short".into());
            }
            let (kem_ciphertext, sealed) = raw.split_at(KEM_CIPHERTEXT);
            let decapsulation = kem_secret(&unb64(secret)?)?;
            let kem_ciphertext = Ciphertext::<MlKem768>::try_from(kem_ciphertext)
                .map_err(|_| "bad kem ciphertext")?;
            let mut shared = decapsulation
                .decapsulate(&kem_ciphertext)
                .map_err(|_| "decapsulation failed")?;
            let mut root = derive_root(&shared, context)?;
            shared.zeroize();
            let (send, mut recv, mut bootstrap) = split_root_recipient(&root);
            root.zeroize();
            let plaintext = unseal(&bootstrap, context, sealed)?;
            bootstrap.zeroize();
            let session = PqSession {
                send: b64(&send),
                recv: b64(&recv),
            };
            recv.zeroize();
            Ok(json!({ "session": serde_json::to_string(&session)?, "plaintext": plaintext }))
        }
    }
}

/// Splits the root secret into the initiator's directional chains and the
/// one-off bootstrap message key.
fn split_root(root: &[u8]) -> ([u8; KEY], [u8; KEY], [u8; KEY]) {
    (
        expand(root, b"messenger-pq1-chain-i2r"),
        expand(root, b"messenger-pq1-chain-r2i"),
        expand(root, b"messenger-pq1-bootstrap"),
    )
}

/// The recipient mirrors the initiator's chains.
fn split_root_recipient(root: &[u8]) -> ([u8; KEY], [u8; KEY], [u8; KEY]) {
    let (i2r, r2i, bootstrap) = split_root(root);
    (r2i, i2r, bootstrap)
}
