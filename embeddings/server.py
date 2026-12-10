"""Private CPU inference service. No database, remote inference, access log or document persistence."""
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Lock

import numpy as np
import onnxruntime as ort
from huggingface_hub import hf_hub_download
from tokenizers import Tokenizer

MODEL = 'intfloat/multilingual-e5-small'
REVISION = '614241f622f53c4eeff9890bdc4f31cfecc418b3'
MODEL_KEY = 'multilingual-e5-small-614241f6-qint8-v1'
MODEL_FILE = 'onnx/model_qint8_avx512_vnni.onnx'


class Encoder:
    def __init__(self, weights_file=MODEL_FILE):
        os.environ.setdefault('HF_HUB_DISABLE_TELEMETRY', '1')
        os.environ.setdefault('TOKENIZERS_PARALLELISM', 'false')
        tokenizer = hf_hub_download(MODEL, 'tokenizer.json', revision=REVISION)
        weights = hf_hub_download(MODEL, weights_file, revision=REVISION)
        self.tokenizer = Tokenizer.from_file(tokenizer)
        self.tokenizer.enable_truncation(max_length=512)
        self.tokenizer.enable_padding(pad_id=1, pad_token='<pad>')
        settings = ort.SessionOptions()
        settings.intra_op_num_threads = max(1, min(int(os.environ.get('EMBEDDING_THREADS', '2')), 8))
        settings.inter_op_num_threads = 1
        self.session = ort.InferenceSession(weights, settings, providers=['CPUExecutionProvider'])
        self.names = {item.name for item in self.session.get_inputs()}

    def encode(self, texts, kind):
        pieces = []
        for document, text in enumerate(texts):
            if kind == 'query':
                pieces.append((document, 0, 'query: ' + text))
                continue
            # Tokenize without truncation to preserve the tail of 4096-character messages.
            self.tokenizer.no_truncation()
            offsets = self.tokenizer.encode(text, add_special_tokens=False).offsets
            self.tokenizer.enable_truncation(max_length=512)
            for part, start in enumerate(range(0, max(1, len(offsets)), 320)):
                if part >= 32:
                    raise ValueError('Too many chunks')
                end = min(start + 384, len(offsets))
                fragment = text[offsets[start][0]:offsets[end - 1][1]] if offsets else text
                pieces.append((document, part, 'passage: ' + fragment))
                if end == len(offsets):
                    break
        items = []
        for start in range(0, len(pieces), 8):
            batch = pieces[start:start + 8]
            encoded = self.tokenizer.encode_batch([part[2] for part in batch])
            ids = np.asarray([item.ids for item in encoded], dtype=np.int64)
            mask = np.asarray([item.attention_mask for item in encoded], dtype=np.int64)
            inputs = {'input_ids': ids, 'attention_mask': mask}
            if 'token_type_ids' in self.names:
                inputs['token_type_ids'] = np.zeros_like(ids)
            output = self.session.run(None, {k: v for k, v in inputs.items() if k in self.names})[0]
            if output.ndim == 3:
                vectors = (output * mask[:, :, None]).sum(axis=1) / mask.sum(axis=1)[:, None]
            else:
                vectors = output
            vectors = vectors / np.maximum(np.linalg.norm(vectors, axis=1, keepdims=True), 1e-12)
            for (document, part, _), vector in zip(batch, vectors):
                if vector.shape != (384,) or not np.isfinite(vector).all():
                    raise RuntimeError('Invalid model output')
                items.append({'document': document, 'part': part, 'vector': vector.tolist()})
        return {'model': MODEL_KEY, 'items': items}


def main():
    encoder = Encoder()
    busy = Lock()

    class Handler(BaseHTTPRequestHandler):
        def setup(self):
            super().setup()
            self.connection.settimeout(15)

        def log_message(self, *args):
            pass

        def reply(self, status, value):
            data = json.dumps(value, allow_nan=False).encode()
            self.send_response(status)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(data)))
            self.send_header('Cache-Control', 'no-store')
            self.end_headers()
            try:
                self.wfile.write(data)
            except (BrokenPipeError, ConnectionResetError):
                pass

        def do_GET(self):
            if self.path == '/health':
                self.reply(200, {'model': MODEL_KEY})
            else:
                self.reply(404, {'error': 'not_found'})

        def do_POST(self):
            if self.path != '/embed':
                self.reply(404, {'error': 'not_found'})
                return
            try:
                size = int(self.headers.get('Content-Length', '0'))
                if size < 1 or size > 262144 or self.headers.get('Transfer-Encoding'):
                    self.reply(413, {'error': 'invalid_size'})
                    return
                request = json.loads(self.rfile.read(size))
                texts = request.get('texts')
                kind = request.get('kind')
                if (request.get('model') != MODEL_KEY or kind not in ('query', 'passage')
                        or not isinstance(texts, list) or not 1 <= len(texts) <= (1 if kind == 'query' else 8)
                        or any(not isinstance(t, str) or not t.strip() or len(t) > (512 if kind == 'query' else 4096) for t in texts)):
                    raise ValueError('Invalid batch')
            except (ValueError, TypeError, AttributeError, TimeoutError):
                self.reply(400, {'error': 'invalid_request'})
                return
            if not busy.acquire(timeout=20):
                self.reply(429, {'error': 'busy'})
                return
            try:
                self.reply(200, encoder.encode(texts, kind))
            except Exception:
                self.reply(503, {'error': 'inference_failed'})
            finally:
                busy.release()

    server = ThreadingHTTPServer((os.environ.get('EMBEDDING_HOST', '127.0.0.1'), int(os.environ.get('EMBEDDING_PORT', '8091'))), Handler)
    server.daemon_threads = True
    print('Embedding service ready', flush=True)
    server.serve_forever()


if __name__ == '__main__':
    main()
