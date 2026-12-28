"""
Yakkinator - Voice Designer API Server
Creates an original voice from a text description ("a raspy middle-aged man with a warm Scottish
accent"). The app saves the clip the user picks to the voice library, where Echo-TTS and
IndexTTS-2 clone it like any other sample.

One script, four designers, each run from its own venv because their dependencies clash:
  --engine breeze  BreezeBlue/Breeze-TTS-2 (code Apache-2.0, model non-commercial): the app's default.
                   Follows free-form descriptions; English and Chinese; acts out inline events such as
                   (laugh) or (sigh). NVIDIA GPU only. Its inference code isn't a package: --code-dir is a checkout of
                   github.com/breezeblue-ai/breeze-tts.
  --engine qwen    Qwen/Qwen3-TTS-12Hz-1.7B-VoiceDesign (Apache-2.0): best all-round prompt
                   following; 10 languages; reads Irish/Scottish requests as American.
  --engine moss    OpenMOSS-Team/MOSS-VoiceGenerator + MOSS-Audio-Tokenizer (Apache-2.0):
                   the only one that does Irish accents; close on Scottish. Transformers 5.
  --engine omnivoice  k2-fsa/OmniVoice (code Apache-2.0, model CC BY-NC): small and fast; takes a
                   fixed attribute list (gender, age, pitch, whisper, English accent), not free text,
                   so a free-form description is reduced to those attributes (see omnivoice_instruct).
(Accent results come from Yakkinator's own test with the CommonAccent accent classifier.)
"""
import sys
for _stream in (sys.stdout, sys.stderr):
    if hasattr(_stream, 'reconfigure'):
        _stream.reconfigure(encoding='utf-8', errors='replace', line_buffering=True)
import os
import io
import random
import asyncio
import argparse
import threading
import warnings
from contextlib import asynccontextmanager

from urllib.parse import quote

import numpy as np
from fastapi import FastAPI, HTTPException
from fastapi.responses import Response
from pydantic import BaseModel
import uvicorn

# qwen-tts imports the `sox` wrapper for a tokenizer this model doesn't use; it only warns
# when the SoX program is missing, so keep that out of the log.
warnings.filterwarnings("ignore", message=".*SoX could not be found.*")

ENGINE_NAMES = {"qwen": "Qwen3-TTS VoiceDesign", "moss": "MOSS-VoiceGenerator", "omnivoice": "OmniVoice",
                "breeze": "Breeze TTS 2"}

engine = None       # "qwen" | "moss" | "omnivoice" | "breeze"
designer = None     # engine-specific object with .design(text, instruct, language, opts) -> (audio, sr)
load_error = None
_infer_lock = threading.Lock()


def _device():
    import torch
    # Without an NVIDIA GPU everything runs on the CPU: slower, but it works. YAK_DESIGN_DEVICE overrides.
    device = os.environ.get("YAK_DESIGN_DEVICE") or ("cuda:0" if torch.cuda.is_available() else "cpu")
    if device.startswith("cuda") and not torch.cuda.is_available():
        raise RuntimeError(f"YAK_DESIGN_DEVICE is {device}, but PyTorch finds no CUDA GPU.")
    print(f"[DESIGN] Device: {device}")
    return device


class QwenDesigner:
    def __init__(self, model_dir):
        import torch
        from qwen_tts import Qwen3TTSModel
        device = _device()
        self.model = Qwen3TTSModel.from_pretrained(
            model_dir,
            device_map=device,
            dtype=torch.bfloat16 if device.startswith("cuda") else torch.float32,
            # flash-attn doesn't build on Windows; PyTorch's SDPA kernel is used instead
            attn_implementation="sdpa",
        )

    def design(self, text, instruct, language, opts):
        kwargs = {"max_new_tokens": opts.max_new_tokens}
        if opts.temperature is not None:
            kwargs["temperature"] = opts.temperature
        if opts.top_p is not None:
            kwargs["top_p"] = opts.top_p
        wavs, sr = self.model.generate_voice_design(text=text, instruct=instruct, language=language or "Auto", **kwargs)
        return wavs[0], sr


class MossDesigner:
    def __init__(self, model_dir, codec_dir):
        import torch
        from transformers import AutoModel, AutoProcessor
        device = _device()
        if device.startswith("cuda"):
            # MOSS's own advice: the cuDNN SDPA backend is broken for this model
            torch.backends.cuda.enable_cudnn_sdp(False)
        dtype = torch.bfloat16 if device.startswith("cuda") else torch.float32
        # Local folders, not repo ids: the remote code turns ids into Windows paths and breaks
        self.processor = AutoProcessor.from_pretrained(model_dir, trust_remote_code=True,
                                                       normalize_inputs=True, codec_path=codec_dir)
        self.model = AutoModel.from_pretrained(model_dir, trust_remote_code=True,
                                               attn_implementation="sdpa" if device.startswith("cuda") else "eager",
                                               torch_dtype=dtype).to(device).eval()
        self.device = device
        # The audio tokenizer is big (~7 GB in fp32) and only decodes here: keep it on the GPU when
        # there's room, otherwise decode on the CPU (slower, but it doesn't run out of memory)
        codec_device = "cpu"
        if device.startswith("cuda"):
            free, _ = torch.cuda.mem_get_info()
            if free > 9 * 1024 ** 3:
                codec_device = device
        self.processor.audio_tokenizer = self.processor.audio_tokenizer.to(codec_device)
        print(f"[DESIGN] MOSS audio tokenizer on {codec_device}")

    def design(self, text, instruct, language, opts):
        import torch
        batch = self.processor([[self.processor.build_user_message(text=text, instruction=instruct)]], mode="generation")
        with torch.no_grad():
            outputs = self.model.generate(input_ids=batch["input_ids"].to(self.device),
                                          attention_mask=batch["attention_mask"].to(self.device))
        message = list(self.processor.decode(outputs))[0]
        audio = message.audio_codes_list[0].float().cpu().numpy()
        return audio, self.processor.model_config.sampling_rate


# OmniVoice's voice design understands only these attributes, one per category
# (docs/voice-design.md in k2-fsa/OmniVoice). Free-form descriptions are reduced to them by keyword.
_OMNI_GENDER = [("female", r"\b(female|woman|women|girl|lady|she|her)\b"),
                ("male", r"\b(male|man|men|boy|guy|gentleman|he|his)\b")]
_OMNI_AGE_WORDS = [("child", r"\b(child|kid|little (girl|boy)|toddler)\b"),
                   ("teenager", r"\b(teen|teens|teenage|teenager|adolescent)\b"),
                   ("middle-aged", r"\b(middle[- ]aged|forties|fifties)\b"),
                   ("elderly", r"\b(elderly|old|older|senior|grandma|grandmother|grandpa|grandfather|sixties|seventies|eighties)\b"),
                   ("young adult", r"\b(young|twenties|thirties|adult)\b")]
_OMNI_PITCH = [("very low pitch", r"\b(very (low|deep)|bass)\b"),
               ("very high pitch", r"\b(very high|squeaky)\b"),
               ("low pitch", r"\b(low|deep|contralto|baritone|alto)\b"),
               ("high pitch", r"\b(high[- ]pitch(ed)?|soprano|shrill|falsetto)\b"),
               ("moderate pitch", r"\b(moderate|medium|mid)[- ]pitch(ed)?\b")]
# Accents the model knows; nearby ones map to the closest it has
_OMNI_ACCENT = [("american accent", r"\b(american|us|southern|texan|new york|californian)\b"),
                ("british accent", r"\b(british|english accent|uk|london|cockney|scottish|scots|irish|welsh|rp)\b"),
                ("australian accent", r"\b(australian|aussie|new zealand|kiwi)\b"),
                ("canadian accent", r"\bcanadian\b"),
                ("indian accent", r"\b(indian|hindi|desi)\b"),
                ("chinese accent", r"\b(chinese|mandarin|cantonese)\b"),
                ("korean accent", r"\bkorean\b"),
                ("japanese accent", r"\bjapanese\b"),
                ("portuguese accent", r"\b(portuguese|brazilian)\b"),
                ("russian accent", r"\b(russian|eastern[- ]european|slavic|polish|hungarian|ukrainian|czech|serbian|bulgarian|romanian)\b")]
_OMNI_ALL = {v for table in (_OMNI_GENDER, _OMNI_AGE_WORDS, _OMNI_PITCH, _OMNI_ACCENT) for v, _ in table} | {"whisper"}


def _age_from_number(n):
    return ("child" if n < 13 else "teenager" if n < 20 else "young adult" if n < 40
            else "middle-aged" if n < 60 else "elderly")


def omnivoice_instruct(description):
    """Reduce a description to OmniVoice's attribute list ("female, young adult, low pitch, russian accent").
    A description that is already such a list (or is in Chinese) is passed through unchanged."""
    import re
    parts = [p.strip().lower() for p in description.split(",") if p.strip()]
    if (parts and all(p in _OMNI_ALL for p in parts)) or re.search(r"[\u4e00-\u9fff]", description):
        return description

    text = description.lower()
    first = lambda table: next((value for value, pattern in table if re.search(pattern, text)), None)
    found = []
    if gender := first(_OMNI_GENDER):
        found.append(gender)
    # An explicit age ("Female, 28", "28 years old", "in her 40s") beats words like "young"
    m = (re.search(r"\b(?:male|female|man|woman|boy|girl|aged?)\b[\s,:]*(\d{1,2})\b", text)
         or re.search(r"\b(\d{1,2})[\s-]*(?:years?|yrs?|yo\b|y/o)", text))
    decade = re.search(r"\b(?:in (?:his|her|their) )?(\d)0'?s\b", text)
    age = (_age_from_number(int(m.group(1))) if m
           else _age_from_number(int(decade.group(1)) * 10 + 5) if decade
           else first(_OMNI_AGE_WORDS))
    if age:
        found.append(age)
    if pitch := first(_OMNI_PITCH):
        found.append(pitch)
    if re.search(r"\bwhisper", text):
        found.append("whisper")
    if accent := first(_OMNI_ACCENT):
        found.append(accent)
    if not found:
        raise ValueError("OmniVoice only understands gender, age, pitch, whisper and an English accent "
                         "(e.g. \"female, young adult, low pitch, british accent\"), and none of those "
                         "were found in the description.")
    return ", ".join(found)


class OmniVoiceDesigner:
    def __init__(self, model_dir):
        # Transformers 5 swaps in "hub kernels" when the kernels package is installed; they download
        # at load time, which fails offline (HF_HUB_OFFLINE=1), and the plain PyTorch layers are fine
        os.environ.setdefault("USE_HUB_KERNELS", "NO")
        import torch
        from omnivoice import OmniVoice
        device = _device()
        self.model = OmniVoice.from_pretrained(model_dir, device_map=device,
                                               dtype=torch.float16 if device.startswith("cuda") else torch.float32)
        self._prompts = {}  # (path, mtime, transcript) -> VoiceClonePrompt, for /api/speak

    def instruct_for(self, instruct):
        return omnivoice_instruct(instruct)

    def design(self, text, instruct, language, opts):
        audio = self.model.generate(text=text, instruct=instruct)
        return audio[0], 24000

    def clone_prompt(self, ref_audio, ref_text):
        """The voice-clone prompt for a sample (encoded once, then cached). Without a transcript,
        OmniVoice's Whisper transcribes the sample; it is unloaded again right after so it doesn't
        hold GPU memory, and the transcript is reported so the app can store it with the voice."""
        key = (os.path.normcase(os.path.abspath(ref_audio)), os.path.getmtime(ref_audio), ref_text or "")
        prompt = self._prompts.pop(key, None)
        if prompt is None:
            if not ref_text:
                print(f"[SPEAK] No transcript for {os.path.basename(ref_audio)}: transcribing with Whisper...")
            prompt = self.model.create_voice_clone_prompt(ref_audio=ref_audio, ref_text=ref_text or None)
            if not ref_text and self.model._asr_pipe is not None:
                import gc
                import torch
                self.model._asr_pipe = None
                gc.collect()
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
        self._prompts[key] = prompt  # most recently used last
        while len(self._prompts) > 8:
            self._prompts.pop(next(iter(self._prompts)))
        return prompt

    def speak(self, text, prompt, opts):
        audio = self.model.generate(text=text, voice_clone_prompt=prompt, speed=opts.speed,
                                    num_step=opts.num_step, guidance_scale=opts.guidance_scale)
        return audio[0], self.model.sampling_rate or 24000


class BreezeDesigner:
    CFG_SCALE = 4.0         # the model card's value for following a description closely
    MAX_NEW_TOKENS = 1500   # 12.5 frames a second: two minutes of audio
    MAX_SEQ_LEN = 2048

    def __init__(self, model_dir, code_dir):
        from pathlib import Path
        # Breeze's CUDA graphs normally also go through torch.compile, which needs Triton (not in the
        # Windows PyTorch install). The graphs alone already give most of the speed.
        os.environ["TORCH_COMPILE_DISABLE"] = "1"
        device = _device()
        if not device.startswith("cuda"):
            raise RuntimeError("Breeze TTS 2 needs an NVIDIA GPU")
        sys.path.insert(0, code_dir)  # its `breeze_infer` and `models` packages
        from breeze_infer import runtime, templates
        from models.fast_streaming import FastBreezeStreamingRuntime, FastStreamingConfig
        self._templates = templates
        self.tokenizer, self.model, self.audio_tokenizer = runtime.load_runtime(
            Path(model_dir), device=device, attn_implementation="eager")
        runtime.update_generation_config_for_breeze(self.model)
        self.runtime = FastBreezeStreamingRuntime(
            self.model, self.audio_tokenizer,
            FastStreamingConfig(max_new_tokens=self.MAX_NEW_TOKENS, max_seq_len=self.MAX_SEQ_LEN,
                                repetition_penalty=1.1,
                                # Graphs for the two per-frame stages only: run step by step they mostly wait
                                # for Python. The other stages gain little and would need ~14 GB of GPU memory.
                                fast_backbone_decode=True, fast_depth_decoder=True),
            tokenizer=self.tokenizer)

    def design(self, text, instruct, language, opts):
        inputs = self._templates.prepare_inputs(
            self.tokenizer, self.audio_tokenizer, self.model,
            [{"id": "design", "text": text, "instruction": instruct, "speaker": "S0"}],
            self._templates.get_template("tts_instruction"),
            guidance_scale=self.CFG_SCALE, guidance_scale_ref=None, guidance_scale_ins=None)
        # The runtime seeds itself after its first-request setup, so a seed gives practically the same clip again
        chunks = [np.asarray(c.audio, dtype=np.float32).reshape(-1)
                  for c in self.runtime.iter_audio_chunks(inputs, request_id="design", seed=opts.seed)]
        return (np.concatenate(chunks) if chunks else np.zeros(0, dtype=np.float32)), self.runtime.sample_rate


def _load(name: str, model_dir: str, codec_dir: str | None, code_dir: str | None):
    global engine, designer, load_error
    try:
        print(f"[DESIGN] Loading {ENGINE_NAMES[name]} from {model_dir}...")
        if name == "qwen":
            designer = QwenDesigner(model_dir)
        elif name == "moss":
            if not codec_dir:
                raise ValueError("MOSS needs --codec-dir (the MOSS-Audio-Tokenizer folder)")
            designer = MossDesigner(model_dir, codec_dir)
        elif name == "omnivoice":
            designer = OmniVoiceDesigner(model_dir)
        elif name == "breeze":
            if not code_dir:
                raise ValueError("Breeze needs --code-dir (the breeze-tts source folder)")
            designer = BreezeDesigner(model_dir, code_dir)
        else:
            raise ValueError(f"Unknown designer engine: {name}")
        engine = name
        print("[DESIGN] Voice designer loaded successfully.")
    except Exception as e:  # surfaced through /api/health and the log
        load_error = f"{type(e).__name__}: {e}"
        print(f"[DESIGN] FATAL: Failed to load the voice designer: {load_error}")
        sys.exit(1)


@asynccontextmanager
async def lifespan(app: FastAPI):
    _load(os.environ["DESIGN_ENGINE"], os.environ["DESIGN_MODEL_DIR"], os.environ.get("DESIGN_CODEC_DIR") or None,
          os.environ.get("DESIGN_CODE_DIR") or None)
    yield
    print("[DESIGN] Shutting down...")


# No CORS: the only client is the local .NET app.
app = FastAPI(title="Yakkinator Voice Designer API", lifespan=lifespan)


class DesignRequest(BaseModel):
    text: str
    instruct: str
    language: str = "Auto"
    seed: int | None = None
    temperature: float | None = None
    top_p: float | None = None
    max_new_tokens: int = 2048


def _wav_bytes(audio: np.ndarray, sr: int) -> bytes:
    import soundfile as sf
    buf = io.BytesIO()
    sf.write(buf, audio, sr, format='WAV', subtype='PCM_16')
    return buf.getvalue()


@app.get("/api/health")
async def health():
    return {
        "status": "ready" if designer is not None else ("error" if load_error else "loading"),
        "engine": os.environ.get("DESIGN_ENGINE"),
        "model": ENGINE_NAMES.get(os.environ.get("DESIGN_ENGINE", ""), "voice designer"),
        "error": load_error,
    }


@app.post("/api/design")
def design(req: DesignRequest):
    """One candidate voice per call. Plain `def`: FastAPI runs it in a worker thread so
    /api/health stays responsive."""
    if designer is None:
        raise HTTPException(status_code=503, detail="Model not loaded yet")
    text = req.text.strip()
    instruct = req.instruct.strip()
    if not text:
        raise HTTPException(status_code=400, detail="The sample text is empty")
    if not instruct:
        raise HTTPException(status_code=400, detail="Describe the voice you want")

    import torch
    # The seed is what makes a candidate reproducible; report it so the app can store it
    seed = req.seed if req.seed is not None else random.randint(0, 2**31 - 1)
    req.seed = seed
    try:
        # Designers with a fixed vocabulary turn the description into what they understand
        if hasattr(designer, "instruct_for"):
            instruct = designer.instruct_for(instruct)
        with _infer_lock:
            random.seed(seed)
            np.random.seed(seed % (2**32))
            torch.manual_seed(seed)
            if torch.cuda.is_available():
                torch.cuda.manual_seed_all(seed)
            print(f"[DESIGN] {engine} seed {seed}: {instruct[:80]}")
            audio, sr = designer.design(text, instruct, req.language, req)
    except ValueError as e:  # e.g. an unsupported language
        raise HTTPException(status_code=400, detail=str(e))
    except Exception as e:
        raise HTTPException(status_code=500, detail=f"{type(e).__name__}: {e}")

    audio = np.asarray(audio, dtype=np.float32).reshape(-1)
    if audio.size == 0:
        raise HTTPException(status_code=500, detail="Generation produced no audio")
    peak = float(np.max(np.abs(audio)))
    if peak > 1.0:
        audio = audio / peak
    return Response(content=_wav_bytes(audio, int(sr)), media_type="audio/wav",
                    headers={"X-Seed": str(seed), "X-Sample-Rate": str(int(sr)), "X-Engine": engine or "",
                             "X-Instruct": quote(instruct)})


class SpeakRequest(BaseModel):
    text: str
    ref_audio: str               # path to the voice sample on this PC
    ref_text: str | None = None  # what the sample says; transcribed with Whisper when missing
    seed: int | None = None
    num_step: int = 32
    guidance_scale: float = 2.0
    speed: float = 1.0


@app.post("/api/speak")
def speak(req: SpeakRequest):
    """OmniVoice as a speech engine: says `text` in the voice of the sample at `ref_audio`.
    Only for --engine omnivoice (the other designers can't clone a sample)."""
    if designer is None:
        raise HTTPException(status_code=503, detail="Model not loaded yet")
    if not hasattr(designer, "speak"):
        raise HTTPException(status_code=400, detail=f"{ENGINE_NAMES.get(engine, engine)} can't clone a voice sample")
    text = req.text.strip()
    if not text:
        raise HTTPException(status_code=400, detail="The text is empty")
    if not os.path.isfile(req.ref_audio):
        raise HTTPException(status_code=400, detail=f"Voice sample not found: {req.ref_audio}")

    import torch
    seed = req.seed if req.seed is not None else random.randint(0, 2**31 - 1)
    ref_text = (req.ref_text or "").strip() or None
    try:
        with _infer_lock:
            prompt = designer.clone_prompt(req.ref_audio, ref_text)
            random.seed(seed)
            np.random.seed(seed % (2**32))
            torch.manual_seed(seed)
            if torch.cuda.is_available():
                torch.cuda.manual_seed_all(seed)
            print(f"[SPEAK] seed {seed}, {len(text)} chars, voice {os.path.basename(req.ref_audio)}")
            audio, sr = designer.speak(text, prompt, req)
    except ValueError as e:
        raise HTTPException(status_code=400, detail=str(e))
    except Exception as e:
        raise HTTPException(status_code=500, detail=f"{type(e).__name__}: {e}")

    audio = np.asarray(audio, dtype=np.float32).reshape(-1)
    if audio.size == 0:
        raise HTTPException(status_code=500, detail="Generation produced no audio")
    peak = float(np.max(np.abs(audio)))
    if peak > 1.0:
        audio = audio / peak
    headers = {"X-Seed": str(seed), "X-Sample-Rate": str(int(sr))}
    if ref_text is None:
        headers["X-Ref-Text"] = quote(prompt.ref_text)  # the Whisper transcript, for the app to keep
    return Response(content=_wav_bytes(audio, int(sr)), media_type="audio/wav", headers=headers)


@app.post("/api/shutdown")
async def shutdown():
    loop = asyncio.get_running_loop()
    loop.call_later(0.5, lambda: os._exit(0))
    return {"status": "shutting_down"}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=5303)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--engine", default="qwen", choices=sorted(ENGINE_NAMES))
    parser.add_argument("--model-dir", required=True)
    parser.add_argument("--codec-dir", default="")
    parser.add_argument("--code-dir", default="")
    args = parser.parse_args()

    os.environ["DESIGN_ENGINE"] = args.engine
    os.environ["DESIGN_MODEL_DIR"] = os.path.abspath(args.model_dir)
    os.environ["DESIGN_CODEC_DIR"] = os.path.abspath(args.codec_dir) if args.codec_dir else ""
    os.environ["DESIGN_CODE_DIR"] = os.path.abspath(args.code_dir) if args.code_dir else ""
    uvicorn.run(app, host=args.host, port=args.port, log_level="info")
