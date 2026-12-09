"""Prepare local timed captions with released Qwen weights."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import wave

LANGUAGES = {
    "zh": ("Chinese", "chi", "zho"), "yue": ("Cantonese", "yue"),
    "en": ("English", "eng"), "ja": ("Japanese", "jpn"), "ko": ("Korean", "kor"),
    "fr": ("French", "fra", "fre"), "de": ("German", "deu", "ger"),
    "es": ("Spanish", "spa"), "ru": ("Russian", "rus"),
    "pt": ("Portuguese", "por"), "it": ("Italian", "ita"),
}
SAMPLE_RATE = 16000
CHUNK_SAMPLES = SAMPLE_RATE * 32


def progress(message):
    print("@progress " + message, flush=True)


def ffmpeg(executable, *arguments):
    return subprocess.run(
        [executable, "-hide_banner", "-nostdin", *arguments],
        stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
        encoding="utf-8", errors="replace",
    )


def extract_subtitle(executable, source, language, destination):
    streams = ffmpeg(executable, "-i", source).stderr
    matches = re.findall(r"Stream #0:(\d+)(?:\[\S+\])?(?:\(([^)]+)\))?: Subtitle:", streams)
    aliases = {language, *LANGUAGES[language][1:]}
    for index, tag in matches:
        if tag.lower().split("-")[0] not in aliases:
            continue
        result = ffmpeg(executable, "-loglevel", "error", "-y", "-copyts", "-start_at_zero",
                        "-i", source, "-map", f"0:{index}", "-c:s", "webvtt", destination)
        if result.returncode == 0 and "-->" in Path(destination).read_text(encoding="utf-8"):
            return True
        Path(destination).unlink(missing_ok=True)
    return False


def timed_cues(result, offset, duration, language):
    aligned = result.time_stamps
    if not aligned:
        return []
    original = result.text
    tokens = list(aligned)
    spelling = []
    source_indices = []
    for source_index, character in enumerate(original):
        for letter in character.casefold():
            if letter.isalnum():
                spelling.append(letter)
                source_indices.append(source_index)
    normalized = "".join(spelling)
    matches = []
    cursor = 0
    for token in tokens:
        lookup = "".join(letter for letter in token.text.casefold() if letter.isalnum())
        index = normalized.find(lookup, cursor)
        if not lookup or index < 0:
            matches = []
            break
        matches.append(source_indices[index])
        cursor = index + len(lookup)

    cues = []
    parts = []
    start = end = 0.0
    separator = "" if language in ("zh", "yue", "ja") else " "
    for index, token in enumerate(tokens):
        token_start = min(max(float(token.start_time), 0.0), duration)
        token_end = min(max(float(token.end_time), token_start + 0.06), duration)
        if token_end <= token_start:
            continue
        if matches:
            left = 0 if index == 0 else matches[index]
            right = matches[index + 1] if index + 1 < len(matches) else len(original)
            part = original[left:right]
        else:
            part = token.text if not parts else separator + token.text
        if not parts:
            start = token_start
        parts.append(part)
        end = max(end, token_end)
        text = "".join(parts).strip()
        sentence_end = text.endswith(("。", "？", "！", ".", "?", "!"))
        next_start = float(tokens[index + 1].start_time) if index + 1 < len(tokens) else duration
        if end - start >= 4 or len(text) >= 70 or sentence_end or next_start - end >= 0.55:
            cues.append(dict(Start=offset + start, End=offset + end, Text=text))
            parts, end = [], 0.0
    if parts:
        cues.append(dict(Start=offset + start, End=offset + end, Text="".join(parts).strip()))
    return cues


def generate(audio, source_language):
    import numpy as np
    import torch
    from qwen_asr import Qwen3ASRModel

    device = "cuda:0" if torch.cuda.is_available() and torch.cuda.is_bf16_supported() else "cpu"
    dtype = torch.bfloat16 if device != "cpu" else torch.float32
    progress("正在加载本地点播语音模型。首次使用会下载公开模型…")
    asr_path = model_path("Qwen/Qwen3-ASR-1.7B")
    align_path = model_path("Qwen/Qwen3-ForcedAligner-0.6B")
    model = Qwen3ASRModel.from_pretrained(
        asr_path, dtype=dtype, device_map=device,
        max_inference_batch_size=1, max_new_tokens=2048,
        forced_aligner=align_path,
        forced_aligner_kwargs={"dtype": dtype, "device_map": device},
    )
    cues = []
    with wave.open(audio, "rb") as reader:
        total = reader.getnframes()
        while reader.tell() < total:
            offset = reader.tell()
            pcm = np.frombuffer(reader.readframes(CHUNK_SAMPLES), dtype="<i2").astype(np.float32)
            pcm /= 32768.0
            if len(pcm) == CHUNK_SAMPLES and reader.tell() < total:
                # Prefer a quiet boundary near the end instead of cutting words at a fixed instant.
                window = SAMPLE_RATE // 10
                tail = pcm[-30 * window:].reshape(-1, window)
                cut = len(pcm) - 30 * window + int(np.argmin(np.mean(tail ** 2, axis=1))) * window + window // 2
                pcm = pcm[:cut]
                reader.setpos(offset + cut)
            progress(f"正在识别并对齐字幕 · {reader.tell() * 100 // total}%")
            if pcm.size == 0 or np.max(np.abs(pcm)) < 0.0001:
                continue
            result = model.transcribe(audio=(pcm, SAMPLE_RATE),
                                      language=LANGUAGES[source_language][0], return_time_stamps=True)[0]
            cues.extend(timed_cues(result, offset / SAMPLE_RATE, len(pcm) / SAMPLE_RATE, source_language))
    return cues


def model_path(model):
    from huggingface_hub import snapshot_download as huggingface_snapshot
    from modelscope import snapshot_download

    cache = str(Path(os.environ["HF_HOME"]) / "modelscope")
    patterns = ["*.json", "*.safetensors", "*.txt", "*.model", "*.tiktoken"]
    for download, options in (
        (snapshot_download, {"cache_dir": cache, "allow_file_pattern": patterns}),
        (huggingface_snapshot, {"allow_patterns": patterns}),
    ):
        try:
            return download(model, local_files_only=True, **options)
        except Exception:
            pass
    try:
        return snapshot_download(model, cache_dir=cache, allow_file_pattern=patterns)
    except Exception as error:
        progress(f"ModelScope 下载暂不可用，正在尝试 Hugging Face · {model}")
        try:
            return huggingface_snapshot(model, allow_patterns=patterns)
        except Exception:
            raise RuntimeError(f"无法下载 {model}，请检查网络后重试。ModelScope：{error}") from None


def main(source, language, output, audio, embedded):
    import imageio_ffmpeg

    executable = imageio_ffmpeg.get_ffmpeg_exe()
    progress("正在检查媒体字幕轨道…")
    if extract_subtitle(executable, source, language, embedded):
        return
    progress("正在本地读取课程音频…")
    result = ffmpeg(executable, "-loglevel", "error", "-y", "-copyts", "-start_at_zero",
                    "-i", source, "-map", "0:a:0", "-vn", "-af", "aresample=16000:async=1:first_pts=0",
                    "-ar", str(SAMPLE_RATE), "-ac", "1", "-c:a", "pcm_s16le", audio)
    if result.returncode:
        raise RuntimeError("无法读取媒体音轨。请选择可播放的本地视频或音频。")
    cues = generate(audio, language)
    Path(output).write_text(json.dumps(cues, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except Exception as error:
        print(f"{type(error).__name__}: {error}", file=sys.stderr)
        sys.exit(1)
