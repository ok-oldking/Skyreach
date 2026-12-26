"""Runs GSV-TTS-Lite for Skyreach, which writes this file next to its private Python and starts it.

It listens on this PC only, asks for the token that Skyreach made for this run, and reads one sentence at a time.
"""
import argparse
import hmac
import importlib.util
import json
import logging
import os
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer


def check():
    """Try each graphics card for real: a wheel without code for a card still lists that card."""
    import torch
    import torchaudio
    cards = []
    for i in range(torch.cuda.device_count()):
        card = {"name": torch.cuda.get_device_name(i), "error": ""}
        try:
            x = torch.randn(64, 64, device=f"cuda:{i}", dtype=torch.float16)
            float((x @ x).float().sum())
        except Exception as error:
            card["error"] = str(error).splitlines()[0]
        cards.append(card)
    return {"torch": torch.__version__, "torchaudio": torchaudio.__version__, "cuda": torch.version.cuda,
            "architectures": torch.cuda.get_arch_list(), "cards": cards}


class Voice:
    def __init__(self, models):
        import numpy
        import torch
        from gsv_tts import TTS
        if not torch.cuda.is_available():
            raise RuntimeError("CUDA is not available to PyTorch")
        # Its log has the text of every reply.
        logging.getLogger().setLevel(logging.WARNING)
        self.numpy, self.torch = numpy, torch
        # Flash Attention is optional: it is used when somebody installed it into this Python.
        self.flash = importlib.util.find_spec("flash_attn") is not None
        # Without the caches for batches, because sentences come one by one.
        self.tts = TTS(models_dir=models, use_bert=True, use_flash_attn=self.flash, gpt_cache=[(1, 512), (1, 768), (1, 1024)])
        self.flash = self.tts.tts_config.use_flash_attn
        self.weights = None
        self.defaults = str(self.tts.default_gpt_path), str(self.tts.default_sovits_path)
        # Otherwise the first English word in a reply would take seconds. Japanese is loaded when it is needed.
        self.tts.init_language_module("zh", "en")
        self.sample = None

    def load(self, gpt, sovits):
        """The weights are loaded once, and again when others are chosen or a file has changed. "" is the model that comes with the engine."""
        paths = gpt or self.defaults[0], sovits or self.defaults[1]
        weights = [(path, os.stat(path).st_mtime_ns, os.stat(path).st_size) for path in paths]
        if weights == self.weights:
            return
        tts = self.tts
        before = dict(tts.gpt_models), dict(tts.sovits_models)
        # The engine reads with the first model that it has.
        tts.gpt_models.clear()
        tts.sovits_models.clear()
        path = paths[0]
        try:
            tts.load_gpt_model(path)
            path = paths[1]
            tts.load_sovits_model(path)
        except Exception as error:
            tts.gpt_models.clear()
            tts.sovits_models.clear()
            tts.gpt_models.update(before[0])
            tts.sovits_models.update(before[1])
            raise RuntimeError(f"{os.path.basename(path)} could not be loaded as weights of GPT-SoVITS v2, v2Pro or v2ProPlus: {type(error).__name__}: {error}") from error
        tts.default_gpt_path, tts.default_sovits_path = paths
        self.weights = weights
        # What was analyzed belongs to the weights before.
        self.sample = None
        del before
        self.torch.cuda.empty_cache()

    def use(self, audio, text):
        """The sample is analyzed once, and again when its file or its text has changed."""
        info = os.stat(audio)
        sample = (audio, text, info.st_mtime_ns, info.st_size)
        if sample == self.sample:
            return
        self.sample = None
        self.tts.spk_audio_cache.clear()
        self.tts.prompt_audio_cache.clear()
        self.tts.cache_spk_audio(audio)
        self.tts.cache_prompt_audio(audio, text)
        self.sample = sample

    def speak(self, text, audio, sample_text, gpt="", sovits=""):
        self.load(gpt, sovits)
        self.use(audio, sample_text)
        clips = self.tts.infer_stream(audio, audio, sample_text, text, debug=False)
        try:
            for clip in clips:
                sound = self.numpy.nan_to_num(clip.audio_data)
                yield (self.numpy.clip(sound, -1, 1) * 32767).astype("<i2").tobytes()
        finally:
            clips.close()
            # A sentence that was stopped halfway would be heard at the start of the next one.
            for model in self.tts.sovits_models.values():
                model.vq_model.enc_p.y_overlap = None


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    timeout = 30
    voice = None
    token = ""

    def log_message(self, *_):
        pass

    def fail(self, status, message):
        body = json.dumps({"error": {"message": message}}).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def chunk(self, data):
        self.wfile.write(b"%x\r\n%s\r\n" % (len(data), data))

    def do_POST(self):
        self.close_connection = True
        parts = None
        try:
            if not hmac.compare_digest(self.headers.get("Authorization", "").encode(), f"Bearer {self.token}".encode()):
                return self.fail(403, "wrong token")
            size = int(self.headers.get("Content-Length", 0))
            if self.path != "/speech" or not 0 < size <= 1 << 20:
                return self.fail(400, "wrong request")
            request = json.loads(self.rfile.read(size))
            try:
                parts = self.voice.speak(request["text"], request["audio"], request["audio_text"], request.get("gpt", ""), request.get("sovits", ""))
                first = next(parts, b"")
            except Exception as error:
                logging.exception("could not read")
                return self.fail(500, f"{type(error).__name__}: {error}")
            self.send_response(200)
            self.send_header("Content-Type", "audio/pcm")
            self.send_header("Transfer-Encoding", "chunked")
            self.send_header("Connection", "close")
            self.end_headers()
            if first:
                self.chunk(first)
            for part in parts:
                if part:
                    self.chunk(part)
            # Without this end, Skyreach knows that something is missing.
            self.wfile.write(b"0\r\n\r\n")
        except (ConnectionError, TimeoutError):
            pass  # The reading was stopped.
        finally:
            if parts is not None:
                parts.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--models")
    options = parser.parse_args()
    if options.check:
        print("SKYREACH " + json.dumps(check()), flush=True)
        return
    Handler.token = os.environ.pop("SKYREACH_GSV_TOKEN")
    Handler.voice = Voice(options.models)
    server = HTTPServer(("127.0.0.1", 0), Handler)
    print("SKYREACH " + json.dumps({"port": server.server_port, "rate": Handler.voice.tts.samplerate, "flash_attention": Handler.voice.flash}), flush=True)
    server.serve_forever()


if __name__ == "__main__":
    sys.exit(main())
