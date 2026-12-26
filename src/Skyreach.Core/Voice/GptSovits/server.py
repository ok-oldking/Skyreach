"""Runs an installed GPT-SoVITS for Skyreach, in the Python that comes with it and with its folder as the current one.

Skyreach passes this file in through the standard input, so nothing is written into that folder. It listens on this PC only, asks for the
token that Skyreach made for this run, and reads one sentence at a time.
"""
import copy
import hmac
import json
import logging
import os
import re
import select
import socket
import sys
import types
from http.server import BaseHTTPRequestHandler, HTTPServer

# From the best one. An installation can lack some of them.
VERSIONS = ["v2ProPlus", "v2Pro", "v2", "v4", "v3", "v1"]


class Quiet:
    """Some versions of GPT-SoVITS keep a log with the text of everything that they read."""

    def __getattr__(self, name):
        return lambda *_, **__: None


def choose_device(wanted):
    """The graphics card that Skyreach left visible, tried for real: an old PyTorch lists a new card that it has no code for."""
    import torch
    if wanted == "cpu":
        return "cpu", False
    try:
        x = torch.ones(8, 8, device="cuda:0")
        float((x @ x).sum())
        major = torch.cuda.get_device_capability(0)[0]
        # GTX cards make noise with half precision.
        return "cuda:0", major >= 8 or "RTX" in torch.cuda.get_device_name(0)
    except Exception as error:
        if wanted == "cuda":
            raise RuntimeError(f"the PyTorch of this installation cannot use the graphics card: {str(error).splitlines()[0]}") from error
        return "cpu", False


def language(text):
    """The names that GPT-SoVITS has: zh and en also read English words, and auto looks at each part."""
    if re.search("[\u3040-\u30ff\uac00-\ud7af]", text):
        return "auto"
    return "zh" if re.search("[\u3400-\u9fff]", text) else "en"


class Voice:
    def __init__(self, wanted):
        self.device, self.half = choose_device(wanted)
        sys.modules["tools.logger"] = types.ModuleType("tools.logger")
        sys.modules["tools.logger"].logger = Quiet()
        from GPT_SoVITS.TTS_infer_pack.TTS import TTS, TTS_Config
        # Loading a model would write it into the settings of the installation, which belong to the user.
        TTS_Config.save_configs = lambda *_, **__: None
        self.engine, self.config = TTS, TTS_Config
        self.tts = self.weights = self.sample = None

    def defaults(self):
        for version in VERSIONS:
            known = self.config.default_configs.get(version, {})
            paths = known.get("t2s_weights_path", ""), known.get("vits_weights_path", "")
            if all(os.path.isfile(path) for path in paths):
                return paths
        raise RuntimeError("this installation has no pretrained models of its own. Choose the GPT and SoVITS weights")

    def load(self, gpt, sovits):
        """The weights are loaded once, and again when others are chosen or a file has changed. "" is what comes with the installation."""
        paths = (gpt, sovits) if gpt and sovits else self.defaults()
        weights = [(path, os.stat(path).st_mtime_ns, os.stat(path).st_size) for path in paths]
        if weights == self.weights:
            return
        # What was analyzed belongs to the weights before. After an error, everything is loaded again.
        tts, self.tts, self.weights, self.sample = self.tts, None, None, None
        try:
            if tts is None:
                custom = {"device": self.device, "is_half": self.half, "version": "v2", "t2s_weights_path": paths[0], "vits_weights_path": paths[1],
                          "bert_base_path": "GPT_SoVITS/pretrained_models/chinese-roberta-wwm-ext-large",
                          "cnhuhbert_base_path": "GPT_SoVITS/pretrained_models/chinese-hubert-base"}
                self.config._load_configs = lambda *_: {"custom": custom}
                tts = self.engine(self.config("skyreach"))
                self.empty = copy.deepcopy(tts.prompt_cache)
            else:
                tts.init_t2s_weights(paths[0])
                tts.init_vits_weights(paths[1])
        except Exception as error:
            names = " and ".join(os.path.basename(path) for path in paths)
            raise RuntimeError(f"{names} could not be loaded: {type(error).__name__}: {error}") from error
        self.tts, self.weights = tts, weights

    def speak(self, text, audio, sample_text, gpt="", sovits=""):
        """Yields the sample rate and the sound of each part of the text."""
        self.load(gpt, sovits)
        info = os.stat(audio)
        sample = (audio, sample_text, info.st_mtime_ns, info.st_size)
        if sample != self.sample:
            self.tts.prompt_cache = copy.deepcopy(self.empty)
        self.sample = None
        known = self.tts.configs.languages
        # A sentence stays whole, which sounds best. Only a very long one is read in parts, because the model loses its way in it.
        parts = self.tts.run({
            "text": text, "text_lang": language(text) if language(text) in known else "auto",
            "ref_audio_path": audio, "prompt_text": sample_text, "prompt_lang": language(sample_text) if language(sample_text) in known else "auto",
            "text_split_method": "cut0" if len(text) <= 80 else "cut5", "return_fragment": True,
        })
        try:
            for rate, sound in parts:
                # It gives this second of silence before it raises an error, and for a text without words.
                if rate == 16000 and not sound.any():
                    continue
                yield rate, sound.astype("<i2").tobytes()
        finally:
            parts.close()
        self.sample = sample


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

    def gone(self):
        """The reading was stopped while the sentence before it was still being made."""
        return bool(select.select([self.connection], [], [], 0)[0]) and not self.connection.recv(1, socket.MSG_PEEK)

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
            if self.gone():
                return
            try:
                parts = self.voice.speak(request["text"], request["audio"], request["audio_text"], request.get("gpt", ""), request.get("sovits", ""))
                rate, first = next(parts, (0, b""))
            except Exception as error:
                return self.fail(500, f"{type(error).__name__}: {error}")
            self.send_response(200)
            self.send_header("Content-Type", "audio/pcm")
            self.send_header("X-Sample-Rate", str(rate))
            self.send_header("Transfer-Encoding", "chunked")
            self.send_header("Connection", "close")
            self.end_headers()
            if first:
                self.chunk(first)
            for _, part in parts:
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
    answer = sys.stdout
    # Other versions print the text instead.
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
    logging.disable(logging.WARNING)
    sys.path += [os.getcwd(), os.path.join(os.getcwd(), "GPT_SoVITS")]
    Handler.token = os.environ.pop("SKYREACH_GSV_TOKEN")
    Handler.voice = Voice(os.environ.pop("SKYREACH_GSV_DEVICE", ""))
    server = HTTPServer(("127.0.0.1", 0), Handler)
    print("SKYREACH " + json.dumps({"port": server.server_port, "device": Handler.voice.device}), file=answer, flush=True)
    server.serve_forever()


if __name__ == "__main__":
    sys.exit(main())
