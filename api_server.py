#!/usr/bin/env python
"""
MiniMax-H3-Image API shim (ComfyUI backend) — tolerant payload edition.

Two ways a client can talk to this stack:
  1) OpenAI style            -> this shim  :8000   (POST /v1/images/generations, /v1/images/edits)
  2) ComfyUI native          -> ComfyUI    :8188   (POST /prompt, API-format graph only)

Extras for debugging a client ("生图工作台") payload:
  * POST /v1/debug/validate-workflow  -> checks an API-format graph against the installed
    ComfyUI node catalog (/object_info): classes, required inputs, combo values, links.
    Returns {"ok": bool, "errors": [...]} without generating anything.
  * LOG_PAYLOADS=1 env -> every /v1 request body (<=2MB) is appended to logs/payloads.log.

The edits endpoint accepts, in one request, any of these shapes:
  multipart/form-data : prompt, size|width+height, seed, response_format,
                        image / images / image[] / image_1..N / file (repeated, any field name)
  application/json    : {"prompt": ..., "size": ..., "images": [b64 | data-url, ...]}
"""
from __future__ import annotations

import argparse
import asyncio
import base64
import io
import json
import math
import os
import re
import time
import uuid

import httpx
import uvicorn
from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

COMFY = os.environ.get("COMFY_URL", "http://127.0.0.1:8188").rstrip("/")
PUBLIC_COMFY = os.environ.get("PUBLIC_COMFY_URL", COMFY).rstrip("/")
API_KEY = os.environ.get("API_KEY", "").strip()
LOG_PAYLOADS = os.environ.get("LOG_PAYLOADS", "0") == "1"
LOG_DIR = os.environ.get("LOG_DIR", "logs")
MIN_AREA = 4 * 1024 * 1024
MAX_AREA = 20 * 1024 * 1024
MAX_REFS = 16
POLL_SEC = 1.0
DEFAULT_TIMEOUT = float(os.environ.get("JOB_TIMEOUT_SEC", "1200"))

# Idle unload: after this many seconds without a generation, free ComfyUI's VRAM and let the
# next prompt load the models again on demand.  Set IDLE_UNLOAD_ENABLED=0 to keep them resident.
IDLE_UNLOAD_ENABLED = os.environ.get("IDLE_UNLOAD_ENABLED", "1") == "1"
IDLE_UNLOAD_SECONDS = int(os.environ.get("IDLE_UNLOAD_SECONDS", "1800"))
LOADED_VRAM_MB = float(os.environ.get("LOADED_VRAM_MB", "6000"))
LAST_ACTIVITY = time.time()
LAST_HISTORY_ID: str | None = None

ARGS: argparse.Namespace
T2I_TEMPLATE: dict | None = None
EDIT_TEMPLATE: dict | None = None
SEMAPHORE: asyncio.Semaphore
T2I_NODES: dict = {}
EDIT_NODES: dict = {}
_OBJECT_INFO: dict | None = None

DEFAULT_MODEL = "minimax-h3-image"
MODEL_PROFILES: dict[str, dict] = {}

# SenseNova prompt-expansion (PE) graphs.  They are run as a separate ComfyUI
# job before generation only when the prompt contains the "-prompt" directive.
PE_T2I_TEMPLATE: dict | None = None
PE_EDIT_TEMPLATE: dict | None = None
PE_T2I_WORKFLOW = "workflows/sensenova_pe_t2i_api.json"
PE_EDIT_WORKFLOW = "workflows/sensenova_pe_i2i_api.json"
MOSS_PE_TEMPLATE: dict | None = None
MOSS_PE_WORKFLOW = "workflows/moss_pe_t2i_api.json"
PE_QWEN_T2I_TEMPLATE: dict | None = None
PE_QWEN_EDIT_TEMPLATE: dict | None = None
PE_QWEN_T2I_WORKFLOW = "workflows/qwen_image_21_pe_t2i_api.json"
PE_QWEN_EDIT_WORKFLOW = "workflows/qwen_image_21_pe_edit_api.json"

# Model ids exposed by this gateway.  H3 remains the default; SenseNova is
# selected by putting one of its ids in the request's "model" field.
PROFILE_SPECS = {
    "minimax-h3-image": {
        "label": "MiniMax-H3-Image",
        "family": "minimax",
        "t2i": "workflows/minimax_h3_t2i_api.json",
        "edit": "workflows/minimax_h3_image_edit_api.json",
        "steps": 6,
        "cfg": 1.0,
        "max_refs": MAX_REFS,
        "min_area": MIN_AREA,
        "max_area": MAX_AREA,
        "max_side": None,
    },
    "sensenova-u1.6": {
        "label": "SenseNova U1.6 Turbo",
        "family": "sensenova",
        "t2i": "workflows/sensenova_u16_t2i_api.json",
        "edit": "workflows/sensenova_u16_edit_api.json",
        "steps": 8,
        "cfg": 1.0,
        "max_refs": 4,
        "min_area": MIN_AREA,
        "max_area": 4096 * 4096,
        "max_side": 4096,
    },
    "sensenova-u1.6-quality": {
        "label": "SenseNova U1.6 Quality",
        "family": "sensenova",
        "t2i": "workflows/sensenova_u16_t2i_quality_api.json",
        "edit": "workflows/sensenova_u16_edit_quality_api.json",
        "steps": 50,
        "cfg": 4.0,
        "max_refs": 4,
        "min_area": MIN_AREA,
        "max_area": 4096 * 4096,
        "max_side": 4096,
    },
    # Official ComfyUI templates: base graph + Self-Correction loop.  These
    # profiles keep the simplified single-pass profiles above available.
    "sensenova-u1.6-self": {
        "label": "SenseNova U1.6 Turbo · 自校正",
        "family": "sensenova",
        "t2i": "workflows/sensenova_u16_t2i_official_api.json",
        "edit": "workflows/sensenova_u16_edit_official_api.json",
        "steps": 8,
        "cfg": 1.0,
        "max_refs": 5,
        "min_area": MIN_AREA,
        "max_area": 4096 * 4096,
        "max_side": 4096,
        "official": True,
        "turbo": True,
        "self_correction": True,
        "iterations": 5,
        "default_size": "2368x1760",
    },
    "sensenova-u1.6-quality-self": {
        "label": "SenseNova U1.6 Quality · 自校正",
        "family": "sensenova",
        "t2i": "workflows/sensenova_u16_t2i_official_api.json",
        "edit": "workflows/sensenova_u16_edit_official_api.json",
        "steps": 50,
        "cfg": 4.0,
        "max_refs": 5,
        "min_area": MIN_AREA,
        "max_area": 4096 * 4096,
        "max_side": 4096,
        "official": True,
        "turbo": False,
        "self_correction": True,
        "iterations": 5,
        "default_size": "2368x1760",
    },
    # MOSS-Image SFT: native ComfyUI graph, 5B DiT + Qwen3.5-9B text encoder.
    # The template defaults to 25 steps / CFG 2.5 / er_sde; set the official
    # quality defaults (50/3.0/euler) through the "quality" profile below.
    "moss-image": {
        "label": "MOSS-Image SFT",
        "family": "moss",
        "t2i": "workflows/moss_image_t2i_api.json",
        "edit": "workflows/moss_image_edit_api.json",
        "steps": 25,
        "cfg": 2.5,
        "edit_steps": 30,
        "edit_cfg": 4.0,
        "sampler": "er_sde",
        "scheduler": "simple",
        "edit_sampler": "euler",
        "edit_scheduler": "normal",
        "max_refs": 4,
        "min_area": 512 * 512,
        "max_area": 4096 * 4096,
        "max_side": 4096,
        "default_size": "1024x1024",
    },
    "moss-image-quality": {
        "label": "MOSS-Image SFT · 50步",
        "family": "moss",
        "t2i": "workflows/moss_image_t2i_api.json",
        "edit": "workflows/moss_image_edit_api.json",
        "steps": 50,
        "cfg": 3.0,
        "edit_steps": 50,
        "edit_cfg": 3.0,
        "sampler": "euler",
        "scheduler": "normal",
        "edit_sampler": "euler",
        "edit_scheduler": "normal",
        "max_refs": 4,
        "min_area": 512 * 512,
        "max_area": 4096 * 4096,
        "max_side": 4096,
        "default_size": "1024x1024",
    },
    # Krea 2 Turbo: 12B DiT + Qwen3-VL-4B, native ComfyUI UNETLoader graph.
    # T2I only; style-reference is a separate ComfyUI node path, not an edit model.
    "krea2": {
        "label": "Krea2 Turbo · INT8",
        "family": "krea2",
        "t2i": "workflows/krea2_t2i_api.json",
        "edit": "",
        "steps": 8,
        "cfg": 1.0,
        "sampler": "euler",
        "scheduler": "simple",
        "max_refs": 0,
        "min_area": 1024 * 1024,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    # Style-expansion and edit profiles all map to a concrete ComfyUI graph;
    # the workbench switches /generations -> /edits when reference images exist.
    "krea2-style": {
        "label": "Krea2 Turbo · 风格扩展",
        "family": "krea2",
        "t2i": "workflows/krea2_t2i_api.json",
        "edit": "",
        "steps": 8,
        "cfg": 1.0,
        "sampler": "euler",
        "scheduler": "simple",
        "max_refs": 0,
        "min_area": 1024 * 1024,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    "krea2-style-i2i": {
        "label": "Krea2 Turbo · 风格图生图",
        "family": "krea2",
        "edit_family": "krea2-edit",
        "t2i": "workflows/krea2_t2i_api.json",
        "edit": "workflows/krea2_edit_api.json",
        "steps": 8,
        "cfg": 1.0,
        "edit_steps": 10,
        "edit_cfg": 1.0,
        "sampler": "euler",
        "scheduler": "simple",
        "max_refs": 1,
        "min_area": 512 * 512,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    "krea2-edit": {
        "label": "Krea2 Turbo · 单图编辑",
        "family": "krea2",
        "edit_family": "krea2-edit",
        "t2i": "workflows/krea2_t2i_api.json",
        "edit": "workflows/krea2_edit_api.json",
        "steps": 8,
        "cfg": 1.0,
        "edit_steps": 10,
        "edit_cfg": 1.0,
        "sampler": "euler",
        "scheduler": "simple",
        "max_refs": 1,
        "min_area": 512 * 512,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    "krea2-edit-2ref": {
        "label": "Krea2 Turbo · 双图编辑",
        "family": "krea2",
        "edit_family": "krea2-edit",
        "t2i": "workflows/krea2_t2i_api.json",
        "edit": "workflows/krea2_edit_2ref_api.json",
        "steps": 8,
        "cfg": 1.0,
        "edit_steps": 10,
        "edit_cfg": 1.0,
        "sampler": "euler",
        "scheduler": "simple",
        "max_refs": 2,
        "min_area": 512 * 512,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    "qwen-image-2.1": {
        "label": "Qwen Image 2.1 · 30步",
        "family": "qwen21",
        "t2i": "workflows/qwen_image_21_t2i_api.json",
        "edit": "workflows/qwen_image_21_edit_api.json",
        "steps": 30,
        "cfg": 1.0,
        "edit_steps": 30,
        "edit_cfg": 1.0,
        "max_refs": 10,
        "min_area": 512 * 512,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
    "qwen-image-2.1-turbo": {
        "label": "Qwen Image 2.1 Turbo · 8步",
        "family": "qwen21",
        "t2i": "workflows/qwen_image_21_turbo_t2i_api.json",
        "edit": "workflows/qwen_image_21_turbo_edit_api.json",
        "steps": 8,
        "cfg": 1.0,
        "edit_steps": 8,
        "edit_cfg": 1.0,
        "max_refs": 10,
        "min_area": 512 * 512,
        "max_area": 2048 * 2048,
        "max_side": 2048,
        "default_size": "1024x1024",
    },
}


# --------------------------------------------------------------------------- #
# graph helpers
# --------------------------------------------------------------------------- #
def nodes_of(workflow: dict, class_type: str) -> list[str]:
    return [nid for nid, n in workflow.items() if n.get("class_type") == class_type]


def detect_nodes(workflow: dict, override: dict) -> dict:
    found: dict = {}
    if override.get("prompt"):
        found["prompt"] = override["prompt"]
        found["prompt_key"] = "text" if "CLIPTextEncode" in json.dumps(workflow[override["prompt"]]) else "prompt"
    else:
        cands = nodes_of(workflow, "CLIPTextEncode")
        if cands:
            found["prompt"] = cands[0]
            found["prompt_key"] = "text"
        else:
            cands = nodes_of(workflow, "MiniMaxH3ImageConditioning")
            if not cands:
                raise SystemExit("cannot find a prompt node (CLIPTextEncode / MiniMaxH3ImageConditioning)")
            found["prompt"] = cands[0]
            found["prompt_key"] = "prompt"
    if override.get("size"):
        found["size"] = override["size"]
    else:
        cands = nodes_of(workflow, "MiniMaxH3ImageConditioning")
        if not cands:
            raise SystemExit("cannot find MiniMaxH3ImageConditioning; pass --size-node")
        found["size"] = cands[0]
    if override.get("seed"):
        found["seed"] = override["seed"]
    else:
        cands = nodes_of(workflow, "KSampler")
        if not cands:
            raise SystemExit("cannot find KSampler; pass --seed-node")
        found["seed"] = cands[0]
    saves = nodes_of(workflow, "SaveImage")
    if not saves:
        raise SystemExit("cannot find SaveImage node")
    found["save"] = override.get("save") or saves[-1]
    loads = nodes_of(workflow, "LoadImage")
    if loads:
        if override.get("image"):
            loads = [override["image"]] + [n for n in loads if n != override["image"]]
        found["images"] = loads
    return found


def detect_sensenova_nodes(workflow: dict, override: dict) -> dict:
    """Node map for the SenseNova U1.6 graphs (T2I and edit)."""
    found: dict = {}
    clips = nodes_of(workflow, "CLIPTextEncode")
    if len(clips) < 2:
        raise SystemExit("SenseNova workflow needs two CLIPTextEncode nodes (positive + negative)")
    found["prompt"] = override.get("prompt") or clips[0]
    found["negative"] = clips[1]
    found["prompt_key"] = "text"
    sizes = nodes_of(workflow, "EmptyHiDreamO1LatentImage")
    if not sizes:
        raise SystemExit("cannot find EmptyHiDreamO1LatentImage in SenseNova workflow")
    found["size"] = override.get("size") or sizes[0]
    samplers = nodes_of(workflow, "KSampler")
    if not samplers:
        raise SystemExit("cannot find KSampler in SenseNova workflow")
    found["samplers"] = samplers
    found["seed"] = override.get("seed") or samplers[0]
    saves = nodes_of(workflow, "SaveImage")
    if not saves:
        raise SystemExit("cannot find SaveImage node in SenseNova workflow")
    found["save"] = override.get("save") or saves[-1]
    refs = nodes_of(workflow, "HiDreamO1ReferenceImages")
    if refs:
        found["ref"] = refs[0]
    loads = nodes_of(workflow, "LoadImage")
    if loads:
        found["images"] = loads
    # Official templates wrap the graph in a StartLoop / EndLoop pair and
    # expose Turbo / Self-Correction through PrimitiveBoolean switches.
    loops = nodes_of(workflow, "StartLoop")
    if loops:
        found["loop"] = loops[0]
    for nid, node in workflow.items():
        if node.get("class_type") == "PrimitiveInt":
            title = str(node.get("_meta", {}).get("title", "")).lower()
            if "seed" in title:
                found["seed_int"] = nid
                break
    ends = nodes_of(workflow, "EndLoop")
    if ends:
        found["end_loop"] = ends[0]
    get_sizes = nodes_of(workflow, "GetImageSize")
    if get_sizes:
        found["get_size"] = get_sizes[0]
    bools = nodes_of(workflow, "PrimitiveBoolean")
    for nid in bools:
        value = workflow[nid].get("inputs", {}).get("value")
        if value is False and "turbo" not in found:
            found["turbo"] = nid
        elif value is True and "self_correction" not in found:
            found["self_correction"] = nid
    for nid, node in workflow.items():
        title = str(node.get("_meta", {}).get("title", ""))
        if node.get("class_type") == "SenseNovaConditioning":
            task = node.get("inputs", {}).get("task")
            if task == "self-correction":
                found["self_conditioning"] = nid
        if node.get("class_type") == "ComfySwitchNode" and "previous latent" in title.lower():
            found["samples_switch"] = nid
    return found


def detect_moss_nodes(workflow: dict, override: dict) -> dict:
    """Node map for the native ComfyUI MOSS-Image T2I/edit graphs."""
    found: dict = {}
    for class_type, key in (
        ("UNETLoader", "unet"), ("CLIPLoader", "clip"), ("VAELoader", "vae"),
        ("KSampler", "seed"), ("SaveImage", "save"),
    ):
        ids = nodes_of(workflow, class_type)
        if ids:
            found[key] = override.get(key) or ids[0]
    if "seed" not in found:
        raise SystemExit("cannot find KSampler in MOSS-Image workflow")
    found["samplers"] = nodes_of(workflow, "KSampler")
    clips = nodes_of(workflow, "CLIPTextEncode")
    if clips:
        found["prompt"] = override.get("prompt") or clips[0]
        if len(clips) > 1:
            found["negative"] = clips[1]
        found["prompt_key"] = "text"
    edits = nodes_of(workflow, "TextEncodeMOSSImageEdit")
    if edits:
        found["edit_positive"] = edits[0]
        if len(edits) > 1:
            found["edit_negative"] = edits[1]
        found["prompt_key"] = "prompt"
    sizes = nodes_of(workflow, "EmptyFlux2LatentImage")
    if sizes:
        found["size"] = override.get("size") or sizes[0]
    get_sizes = nodes_of(workflow, "GetImageSize")
    if get_sizes:
        found["get_size"] = get_sizes[0]
    loads = nodes_of(workflow, "LoadImage")
    if loads:
        found["images"] = loads
    return found


def detect_krea2_nodes(workflow: dict, override: dict) -> dict:
    """Node map for the native Krea2 Turbo T2I graph.

    Krea2 uses a plain UNETLoader + EmptyLatentImage graph, unlike the
    MiniMax H3 graph which carries its size on MiniMaxH3ImageConditioning.
    """
    found: dict = {}
    for class_type, key in (
        ("UNETLoader", "unet"), ("CLIPLoader", "clip"), ("VAELoader", "vae"),
        ("EmptyLatentImage", "size"), ("KSampler", "seed"), ("SaveImage", "save"),
    ):
        ids = nodes_of(workflow, class_type)
        if not ids:
            raise SystemExit(f"cannot find {class_type} in Krea2 workflow")
        found[key] = override.get(key) or ids[0]
    samplers = nodes_of(workflow, "KSampler")
    found["samplers"] = samplers
    clips = nodes_of(workflow, "CLIPTextEncode")
    if not clips:
        raise SystemExit("cannot find CLIPTextEncode in Krea2 workflow")
    found["prompt"] = override.get("prompt") or clips[0]
    found["prompt_key"] = "text"
    return found


def detect_krea2_edit_nodes(workflow: dict, override: dict) -> dict:
    """Node map for the Krea2 identity-edit graph.

    The edit graph uses Krea2EditModelPatch + two Krea2EditGroundedEncode
    nodes (positive/negative) instead of a stock CLIPTextEncode pair.
    """
    found: dict = {}
    for class_type, key in (
        ("UNETLoader", "unet"), ("CLIPLoader", "clip"), ("VAELoader", "vae"),
        ("EmptySD3LatentImage", "size"), ("KSampler", "seed"), ("SaveImage", "save"),
        ("Krea2EditModelPatch", "patch"),
    ):
        ids = nodes_of(workflow, class_type)
        if not ids:
            raise SystemExit(f"cannot find {class_type} in Krea2 edit workflow")
        found[key] = override.get(key) or ids[0]
    found["samplers"] = nodes_of(workflow, "KSampler")
    grounded = nodes_of(workflow, "Krea2EditGroundedEncode")
    if len(grounded) < 2:
        raise SystemExit("Krea2 edit workflow needs positive and negative Krea2EditGroundedEncode nodes")
    found["prompt"] = override.get("prompt") or grounded[0]
    found["negative"] = override.get("negative") or grounded[1]
    found["prompt_key"] = "prompt"
    loads = nodes_of(workflow, "LoadImage")
    if loads:
        found["images"] = loads
    return found


def detect_qwen21_nodes(workflow: dict, override: dict) -> dict:
    """Node map for the native Qwen Image 2.1 T2I/edit graphs.

    Base graphs use a plain KSampler; the official Turbo graphs use
    SamplerCustomAdvanced + RandomNoise + CFGGuider + ManualSigmas.
    """
    found: dict = {}
    for class_type, key in (
        ("UNETLoader", "unet"), ("CLIPLoader", "clip"), ("VAELoader", "vae"),
        ("SaveImage", "save"),
    ):
        ids = nodes_of(workflow, class_type)
        if not ids:
            raise SystemExit(f"cannot find {class_type} in Qwen Image 2.1 workflow")
        found[key] = override.get(key) or ids[0]
    encoders = nodes_of(workflow, "TextEncodeQwenImage21")
    if not encoders:
        raise SystemExit("cannot find TextEncodeQwenImage21 in Qwen Image 2.1 workflow")
    found["prompt"] = override.get("prompt") or encoders[0]
    found["prompt_key"] = "prompt"
    sizes = nodes_of(workflow, "EmptyLatentImage")
    if sizes:
        found["size"] = override.get("size") or sizes[0]
    found["samplers"] = nodes_of(workflow, "KSampler")
    found["cfg_nodes"] = nodes_of(workflow, "CFGGuider")
    found["noise_nodes"] = nodes_of(workflow, "RandomNoise")
    switches = nodes_of(workflow, "ComfySwitchNode")
    if switches:
        found["switch"] = switches[0]
    loads = nodes_of(workflow, "LoadImage")
    if loads:
        found["images"] = loads
    return found


def snap_size(size: str, *, min_area: int = MIN_AREA, max_area: int = MAX_AREA,
              max_side: int | None = None) -> tuple[int, int]:
    try:
        w_s, h_s = str(size).lower().replace("*", "x").split("x")
        w, h = int(float(w_s)), int(float(h_s))
    except Exception:
        raise HTTPException(status_code=400, detail=f"bad size {size!r}; use WIDTHxHEIGHT")
    w, h = max(32, w // 32 * 32), max(32, h // 32 * 32)
    area = w * h
    if area < min_area:
        scale = math.sqrt(min_area / area)
        w, h = max(32, int(round(w * scale)) // 32 * 32), max(32, int(round(h * scale)) // 32 * 32)
    if max_side:
        scale = min(1.0, max_side / max(w, h))
        if scale < 1.0:
            w, h = max(32, int(w * scale) // 32 * 32), max(32, int(h * scale) // 32 * 32)
    if w * h > max_area:
        scale = math.sqrt(max_area / (w * h))
        w, h = max(32, int(w * scale) // 32 * 32), max(32, int(h * scale) // 32 * 32)
    return w, h


LORA_STATE_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "lora_state.json")

# LoRA/category folders are the source of truth.  Each model owns a root
# (F:\ComfyUI\models\<root>) with its own ``loras`` subfolder, so adding a
# new adapter is just dropping it into the right folder.
MODELS_ROOT = os.environ.get("COMFY_MODELS_DIR", r"F:\ComfyUI\models")
LORA_FOLDER_SPECS = [
    ("h3_video", "MiniMax H3 视频", "minimax_h3_video"),
    ("h3_image", "MiniMax H3 图像", "minimax_h3_image"),
    ("moss", "MOSS-Image", "moss_image"),
    ("sensenova", "SenseNova U1.6", "sensenova"),
    ("krea2", "Krea2", "krea2"),
    ("qwen21", "Qwen Image 2.1", "qwen_image_2.1"),
]
LORA_GROUP_LABELS = {key: label for key, label, _folder in LORA_FOLDER_SPECS}
LORA_EXTENSIONS = {".safetensors", ".sft", ".pt", ".ckpt", ".bin", ".pth"}


def _lora_base(name: str) -> str:
    return os.path.basename(str(name or "").replace("\\", "/"))


def classify_lora(name: str) -> str:
    """Find which model folder owns a LoRA file.

    ComfyUI returns bare filenames for extra-path roots, so a filesystem lookup
    under each model's ``loras`` folder is unambiguous even when names contain
    no model keyword.
    """
    base = _lora_base(name)
    for key, _label, folder in LORA_FOLDER_SPECS:
        path = os.path.join(MODELS_ROOT, folder, "loras", base)
        if os.path.isfile(path):
            return key
    # Fallback for a file that was just dropped in but not yet indexed.
    n = base.lower()
    if "sensenova" in n:
        return "sensenova"
    if "moss" in n:
        return "moss"
    if "krea2" in n or "krea-2" in n:
        return "krea2"
    if any(t in n for t in ("h3_image", "h3-image", "h3_img", "tanaami", "chenxing")):
        return "h3_image"
    return "h3_video"


def scan_lora_files() -> dict[str, list[str]]:
    found: dict[str, list[str]] = {key: [] for key, _label, _folder in LORA_FOLDER_SPECS}
    for key, _label, folder in LORA_FOLDER_SPECS:
        base = os.path.join(MODELS_ROOT, folder, "loras")
        if not os.path.isdir(base):
            continue
        try:
            for name in sorted(os.listdir(base), key=str.casefold):
                path = os.path.join(base, name)
                if os.path.isfile(path) and os.path.splitext(name)[1].lower() in LORA_EXTENSIONS:
                    found[key].append(name)
        except OSError:
            pass
    return found


def group_loras(names: list[str]) -> dict[str, list[str]]:
    groups = {key: [] for key in LORA_GROUP_LABELS}
    for name in names:
        groups[classify_lora(name)].append(name)
    return groups


def loras_for_profile(profile: dict | None, names: list[str]) -> list[str]:
    """Return only adapters that are valid for the selected model family."""
    if not profile:
        return list(names)
    family = str(profile.get("family") or "").lower()
    if family == "sensenova":
        return []                    # fixed workflow LoRA; no user adapter
    if family == "qwen21":
        return []                    # Turbo is a separate checkpoint; no user adapter
    if family == "moss":
        return [n for n in names if classify_lora(n) == "moss"]
    if family == "minimax":
        return [n for n in names if classify_lora(n) == "h3_image"]
    if family == "krea2":
        # These two are infrastructure adapters, not user-facing style LoRAs:
        # style_reference is consumed by Krea2StyleReferenceNode, and the rank-64
        # file is a training helper.  Keep the dropdown to actual style/body LoRAs.
        blocked = {"krea2_style_reference.safetensors",
                   "krea2_turbo_lora_rank_64_bf16.safetensors",
                   "Krea2-编辑identity_edit_v1_2.safetensors"}
        items = [n for n in names
                 if classify_lora(n) == "krea2" and _lora_base(n) not in blocked]
        # ComfyUI reports both the root hardlink and the krea2-Cc subfolder
        # copy.  Keep the root name when it exists; expose the nested name only
        # when there is no root-level equivalent.
        roots = {_lora_base(n) for n in items if "\\" not in n and "/" not in n}
        return [n for n in items
                if ("\\" not in n and "/" not in n) or _lora_base(n) not in roots]
    return list(names)

def load_lora_state() -> dict:
    try:
        with open(LORA_STATE_FILE, encoding="utf-8") as fh:
            st = json.load(fh)
        return {"enabled": bool(st.get("enabled")), "name": st.get("name"),
                "strength": float(st.get("strength", 1.0))}
    except Exception:
        return {"enabled": False, "name": None, "strength": 1.0}


def save_lora_state(st: dict) -> None:
    with open(LORA_STATE_FILE, "w", encoding="utf-8") as fh:
        json.dump(st, fh, ensure_ascii=False, indent=2)


# Prompt-embedded LoRA directives:
#   -lora <name>[:strength]                  one adapter
#   -lora <name1>:<s1> <name2>:<s2> ...      serial multi-adapter chain
#   -lora / -lora:0.8                        bare flag (persisted switch / only file)
#   -nolora                                  disable
LORA_HEAD_RE = re.compile(r"(?i)(?:^|\s)--?lora(?=\s|[:：]|$)")
LORA_ITEM_RE = re.compile(
    r"^(?P<name>[^\s:;,，；]+)(?::(?P<strength>\d+(?:\.\d+)?))?$")
NOLORA_RE = re.compile(r"(?i)(?:^|\s)--?nolora\b")

# Prompt-expansion directive: "-prompt" (or "--prompt") anywhere in the prompt.
PROMPT_EXPAND_RE = re.compile(r"(?i)--?prompt\b")

LORA_ALIASES = {
    "尘星": "kook-h3-image-chenxing.safetensors",
    "尘星lora": "kook-h3-image-chenxing.safetensors",
    "chenxing": "kook-h3-image-chenxing.safetensors",
    "kook": "kook-h3-image-chenxing.safetensors",
    "kook-chenxing": "kook-h3-image-chenxing.safetensors",
    # Krea2 community LoRAs used by the portrait workflow.
    "天魔": "krea2-Cc-天魔-身材.safetensors",
    "天魔身材": "krea2-Cc-天魔-身材.safetensors",
    "mj": "krea2-Cc-MJ-影视柔光.safetensors",
    "mj影视柔光": "krea2-Cc-MJ-影视柔光.safetensors",
    "影视柔光": "krea2-Cc-MJ-影视柔光.safetensors",
}


def parse_prompt_loras(prompt: str) -> tuple[str, list[tuple[str, float | None]], bool]:
    """Parse all ``-lora`` directives.

    Returns ``(clean_prompt, [(token, strength), ...], disabled)``.
    One directive may carry several adapters: ``-lora 天魔:0.3 MJ:0.5``.
    Directives are removed from the prompt; order is preserved so the gateway
    can build a deterministic serial LoraLoaderModelOnly chain.
    """
    clean = prompt or ""
    off = bool(NOLORA_RE.search(clean))
    clean = NOLORA_RE.sub(" ", clean)
    heads = list(LORA_HEAD_RE.finditer(clean))
    if not heads:
        return re.sub(r"\s{2,}", " ", clean).strip(), [], off

    items: list[tuple[str, float | None]] = []
    spans: list[tuple[int, int]] = []
    for idx, head in enumerate(heads):
        pos = head.end()
        while pos < len(clean) and clean[pos].isspace():
            pos += 1
        # "-lora:0.8" is a bare flag with an explicit strength.
        if pos < len(clean) and clean[pos] in ":：":
            sm = re.match(r"[:：]\s*(?P<s>\d+(?:\.\d+)?)", clean[pos:])
            if sm:
                items.append(("", float(sm.group("s"))))
                end = pos + sm.end()
            else:
                items.append(("", None))
                end = pos
        else:
            next_start = heads[idx + 1].start() if idx + 1 < len(heads) else len(clean)
            body = clean[pos:next_start].strip()
            parts = [p for p in re.split(r"[\s,，;；]+", body) if p]
            if not parts:
                items.append(("", None))
            for part in parts:
                part = part.rstrip("。.!！?？")
                if not part:
                    continue
                if re.fullmatch(r"\d+(?:\.\d+)?", part):
                    items.append(("", float(part)))
                    continue
                mm = LORA_ITEM_RE.match(part)
                if mm:
                    items.append((mm.group("name"),
                                  float(mm.group("strength")) if mm.group("strength") else None))
                else:
                    items.append((part, None))
            end = next_start
        spans.append((head.start(), end))

    for start, end in reversed(spans):
        clean = clean[:start] + " " + clean[end:]
    return re.sub(r"\s{2,}", " ", clean).strip(), items, off


def parse_prompt_lora(prompt: str) -> tuple[str, str | None, float | None, bool]:
    """Backward-compatible single-LoRA view used by prompt-preparation helpers."""
    clean, items, off = parse_prompt_loras(prompt)
    if items:
        token, strength = items[0]
        return clean, token, strength, off
    return clean, None, None, off


def has_prompt_expand(prompt: str) -> bool:
    return bool(PROMPT_EXPAND_RE.search(prompt or ""))


def strip_prompt_expand(prompt: str) -> str:
    clean = PROMPT_EXPAND_RE.sub(" ", prompt or "")
    return re.sub(r"\s{2,}", " ", clean).strip()


def match_lora_token(token: str, available: list[str]) -> str | None:
    """Exact / stem / substring / alias match against ComfyUI's LoRA folder."""
    token = (token or "").strip()
    if token == "":
        return None
    alias = LORA_ALIASES.get(token.lower()) or LORA_ALIASES.get(token)
    if alias and alias in available:
        return alias
    low = token.lower()
    sub = []
    for entry in available:
        el = entry.lower()
        stem = re.sub(r"\.safetensors$", "", el)
        if low in (el, stem) or low + ".safetensors" == el:
            return entry
        if low in el or low in stem:
            sub.append(entry)
    if sub:
        sub.sort(key=len)
        return sub[0]
    return None


def resolve_lora(name: str | None = None, strength: float | None = None):
    """Per-request override wins over the persisted switch, then DEFAULT_LORA env."""
    if name is not None:
        if str(name).strip().lower() in ("", "none", "off", "false", "0"):
            return None
        return (str(name).strip(), float(strength) if strength is not None else 1.0)
    st = load_lora_state()
    if st["enabled"] and st["name"]:
        return (st["name"], st["strength"] if strength is None else float(strength))
    env = os.environ.get("DEFAULT_LORA", "").strip()
    if env:
        return (env, float(os.environ.get("DEFAULT_LORA_STRENGTH", "1.0")))
    return None


async def available_loras() -> list[str]:
    """Always read the LoRA folder live (ComfyUI rebuilds it per request)."""
    try:
        async with httpx.AsyncClient(timeout=15) as c:
            r = await c.get(f"{COMFY}/object_info/LoraLoaderModelOnly")
            if r.status_code >= 400:
                return []
            node = r.json().get("LoraLoaderModelOnly") or {}
        return list(node["input"]["required"]["lora_name"][0])
    except Exception:
        return []


async def apply_prompt_loras(prompt: str, allowed: list[str] | None = None,
                             default_lora: str | None = None,
                             default_strength: float | None = None):
    """Strip all ``-lora`` / ``-nolora`` directives and resolve them.

    Returns ``(clean_prompt, [(filename, strength), ...] | None, disabled)``.
    ``None`` means "no prompt directive", so the caller may still apply the
    persisted switch.  An empty list means the user explicitly disabled LoRA.
    """
    clean, items, off = parse_prompt_loras(prompt)
    if off:
        return clean, [], True
    if not items:
        if default_lora:
            return clean, [(default_lora, float(default_strength)
                            if default_strength is not None else 1.0)], False
        return clean, None, False
    available = await available_loras()
    if allowed is not None:
        available = [n for n in available if n in set(allowed)]
    resolved: list[tuple[str, float]] = []
    for token, strength in items:
        if token == "":                    # bare "-lora": current switch, or the only file
            st = load_lora_state()
            if st["enabled"] and st["name"] in available:
                resolved.append((st["name"], strength if strength is not None else st["strength"]))
                continue
            if len(available) == 1:
                resolved.append((available[0], strength if strength is not None else 1.0))
                continue
            raise HTTPException(status_code=400,
                                detail={"error": "-lora without a name: several LoRAs available",
                                        "available": available})
        name = match_lora_token(token, available)
        if name is None:
            raise HTTPException(status_code=400,
                                detail={"error": "LoRA not found", "requested": token,
                                        "available": available})
        resolved.append((name, strength if strength is not None else 1.0))
    return clean, resolved, False


async def apply_prompt_directives(prompt: str, allowed: list[str] | None = None):
    """Backward-compatible single-LoRA view of :func:`apply_prompt_loras`."""
    clean, items, off = await apply_prompt_loras(prompt, allowed)
    if items:
        token, strength = items[0]
        return clean, token, strength, off
    return clean, "none" if off else None, None, off


AREA_TIER_PIXELS = {"1K": 1024 ** 2, "2K": 2048 ** 2, "4K": 4096 ** 2}


def resolve_size(size=None, area=None, aspect_ratio=None, *, min_area: int = MIN_AREA,
                 max_area: int = MAX_AREA, max_side: int | None = None) -> tuple[int, int]:
    """Accept OpenAI pixels ("2048x2048"), tiers ("2K"), or MiniMax-style
    {"size": "auto", "area": "2K", "aspect_ratio": "16:9"}."""
    tier = None
    text = str(size).strip().lower() if size is not None else ""
    if text in ("", "auto", "default") or text is None:
        tier = area
    elif re.fullmatch(r"[1-4]k", text):
        tier = text.upper()
    elif re.fullmatch(r"\d+\s*[xX*]\s*\d+", text):
        return snap_size(text, min_area=min_area, max_area=max_area, max_side=max_side)
    else:
        tier = area
    pixels = AREA_TIER_PIXELS.get(str(tier).upper(), None) if tier else None
    if pixels is None:
        pixels = AREA_TIER_PIXELS["2K"]
    rw, rh = 1.0, 1.0
    if aspect_ratio and re.fullmatch(r"\d{1,2}:\d{1,2}", str(aspect_ratio).strip()):
        a, b = str(aspect_ratio).strip().split(":")
        rw, rh = float(a), float(b)
    w = max(32, int(round(math.sqrt(pixels * rw / rh))) // 32 * 32)
    h = max(32, int(round(w * rh / rw)) // 32 * 32)
    return snap_size(f"{w}x{h}", min_area=min_area, max_area=max_area, max_side=max_side)


def build_job(template: dict, ids: dict, *, prompt: str, width: int, height: int,
              seed: int, images: list[str] | None = None,
              lora: str | None = None, lora_strength: float | None = None,
              loras: list[tuple[str, float]] | None = None,
              allowed_loras: list[str] | None = None) -> dict:
    job = json.loads(json.dumps(template))
    job[ids["prompt"]]["inputs"][ids.get("prompt_key", "text")] = prompt
    size_node = job[ids["size"]]["inputs"]
    size_node["width"] = width
    size_node["height"] = height
    if "seed" in job[ids["seed"]]["inputs"]:
        job[ids["seed"]]["inputs"]["seed"] = seed
    img_nodes = ids.get("images") or []
    if img_nodes:  # edit graph: rebuild reference slots 1..N dynamically (model supports 16)
        for key in [k for k in size_node if k.startswith("images.image_")]:
            size_node.pop(key)
        for nid in img_nodes:
            job.pop(nid, None)
        if images:
            if len(images) > MAX_REFS:
                raise HTTPException(status_code=400,
                                    detail=f"MiniMax-H3-Image accepts at most {MAX_REFS} reference images")
            for idx, name in enumerate(images, 1):
                nid = f"ref{idx}"
                job[nid] = {"class_type": "LoadImage", "inputs": {"image": name}}
                size_node[f"images.image_{idx}"] = [nid, 0]

    # A prompt can carry several adapters: "-lora 天魔:0.3 MJ:0.5".
    # ``loras`` (possibly empty for -nolora) wins over the legacy single field.
    if loras is not None:
        lora_items = list(loras)
    else:
        lora_info = resolve_lora(lora, lora_strength)
        # A persisted switch from another model family must not make an
        # unrelated model fail; only an explicitly requested incompatible
        # adapter is an error.
        if (lora_info is not None and allowed_loras is not None
                and lora_info[0] not in allowed_loras and lora is None):
            lora_info = None
        lora_items = [lora_info] if lora_info is not None else []
    if lora_items:
        unet = [nid for nid, n in job.items() if n.get("class_type") == "UNETLoader"]
        if not unet:
            raise HTTPException(status_code=400, detail="workflow has no UNETLoader to attach the LoRA to")
        prev_model: list = [unet[0], 0]
        for idx, (name, strength) in enumerate(lora_items, 1):
            if allowed_loras is not None and name not in allowed_loras:
                raise HTTPException(status_code=400,
                                    detail={"error": "LoRA not compatible with this model",
                                            "requested": name, "available": allowed_loras})
            nid = f"lora_{idx}"
            job[nid] = {"class_type": "LoraLoaderModelOnly",
                        "inputs": {"model": prev_model,
                                   "lora_name": name,
                                   "strength_model": float(strength)}}
            prev_model = [nid, 0]
        for nid, n in job.items():
            if n.get("class_type") in ("KSampler", "KSamplerAdvanced"):
                n["inputs"]["model"] = prev_model
    return job


def build_krea2_edit_job(template: dict, ids: dict, *, prompt: str, negative: str,
                         width: int, height: int, seed: int,
                         images: list[str] | None = None,
                         steps: int = 10, cfg: float = 1.0,
                         loras: list[tuple[str, float]] | None = None,
                         allowed_loras: list[str] | None = None) -> dict:
    """Build the Krea2 identity-edit graph.

    The fixed identity-edit adapter is already in the template; extra
    prompt-requested LoRAs are chained after it, before Krea2EditModelPatch.
    """
    job = json.loads(json.dumps(template))
    job[ids["prompt"]]["inputs"]["prompt"] = prompt
    if ids.get("negative"):
        job[ids["negative"]]["inputs"]["prompt"] = negative or ""
    size_node = job[ids["size"]]["inputs"]
    size_node["width"] = width
    size_node["height"] = height
    for nid in (ids.get("samplers") or [ids["seed"]]):
        inputs = job[nid]["inputs"]
        inputs["seed"] = seed
        inputs["steps"] = steps
        inputs["cfg"] = cfg

    loads = ids.get("images") or []
    if not images:
        raise HTTPException(status_code=400, detail="Krea2 edit needs at least one reference image")
    if len(loads) > 1 and len(images) < len(loads):
        raise HTTPException(status_code=400,
                            detail=f"this Krea2 edit workflow needs {len(loads)} reference images")
    for nid, name in zip(loads, images):
        job[nid]["inputs"]["image"] = name

    base_lora = [nid for nid, node in job.items()
                 if node.get("class_type") == "LoraLoaderModelOnly"]
    prev_model: list = [base_lora[0], 0] if base_lora else [ids["unet"], 0]
    if loras:
        for idx, (name, strength) in enumerate(loras, 1):
            if allowed_loras is not None and name not in allowed_loras:
                raise HTTPException(status_code=400,
                                    detail={"error": "LoRA not compatible with this model",
                                            "requested": name, "available": allowed_loras})
            nid = f"lora_{idx}"
            job[nid] = {"class_type": "LoraLoaderModelOnly",
                        "inputs": {"model": prev_model, "lora_name": name,
                                   "strength_model": float(strength)}}
            prev_model = [nid, 0]
    job[ids["patch"]]["inputs"]["model"] = prev_model
    return job


def build_sensenova_job(template: dict, ids: dict, *, prompt: str, negative: str,
                        width: int, height: int, seed: int,
                        images: list[str] | None = None,
                        steps: int, cfg: float,
                        max_refs: int = 4) -> dict:
    """Build a SenseNova U1.6 graph.

    The Turbo template already contains its fixed 8-step LoRA; the Quality
    template has no LoraLoaderModelOnly and its KSampler points directly at
    the checkpoint.  Editing is wired through HiDreamO1ReferenceImages.
    """
    job = json.loads(json.dumps(template))
    job[ids["prompt"]]["inputs"]["text"] = prompt
    if ids.get("negative"):
        job[ids["negative"]]["inputs"]["text"] = negative or ""
    size_node = job[ids["size"]]["inputs"]
    size_node["width"] = width
    size_node["height"] = height
    sampler = job[ids["seed"]]["inputs"]
    sampler["seed"] = seed
    sampler["steps"] = steps
    sampler["cfg"] = cfg

    if ids.get("ref"):
        ref_node = job[ids["ref"]]["inputs"]
        ref_node["images"] = {}
        for nid in list(ids.get("images") or []):
            job.pop(nid, None)
        if images:
            if len(images) > max_refs:
                raise HTTPException(status_code=400,
                                    detail=f"SenseNova accepts at most {max_refs} reference images")
            for idx, name in enumerate(images, 1):
                nid = f"ref{idx}"
                job[nid] = {"class_type": "LoadImage", "inputs": {"image": name}}
                ref_node["images"][f"image_{idx}"] = [nid, 0]
    return job


def build_sensenova_official_job(template: dict, ids: dict, *, prompt: str, negative: str,
                                 width: int, height: int, seed: int,
                                 images: list[str] | None = None,
                                 steps: int, cfg: float,
                                 max_refs: int = 5,
                                 iterations: int = 5,
                                 turbo: bool = True) -> dict:
    """Build the official SenseNova graph (Base + Self-Correction loop).

    The official template's dynamic widgets are represented by ComfyUI's
    flattened API keys (``mode`` + ``mode.num_iterations`` etc.).  We set the
    loop directly and pin both the base and loop KSamplers so Quality and
    Turbo share the same graph.
    """
    job = json.loads(json.dumps(template))
    job[ids["prompt"]]["inputs"]["text"] = prompt
    if ids.get("negative"):
        job[ids["negative"]]["inputs"]["text"] = negative or ""

    # The official graph varies the loop sampler's seed by iteration:
    # ``expression='a + b'`` where a=iteration_index and b=base seed.  Keep
    # that behavior instead of sampling every refinement with identical noise.
    if ids.get("seed_int"):
        job[ids["seed_int"]]["inputs"]["value"] = seed
    seed_node = None
    if ids.get("loop") and ids.get("seed_int"):
        seed_node = "math_seed"
        job[seed_node] = {
            "class_type": "ComfyMathExpression",
            "inputs": {
                "expression": "a + b",
                "values.a": [ids["loop"], 0],
                "values.b": [ids["seed_int"], 0],
            },
        }
    for idx, nid in enumerate(ids.get("samplers", [])):
        sampler = job[nid]["inputs"]
        sampler["seed"] = [seed_node, 1] if seed_node and idx == 0 else seed
        sampler["steps"] = steps
        sampler["cfg"] = cfg

    if ids.get("turbo"):
        job[ids["turbo"]]["inputs"]["value"] = bool(turbo)
    if ids.get("self_correction"):
        job[ids["self_correction"]]["inputs"]["value"] = True
    if ids.get("self_conditioning") and ids.get("samples_switch"):
        job[ids["self_conditioning"]]["inputs"]["task.samples"] = [ids["samples_switch"], 0]
    if ids.get("loop"):
        loop = job[ids["loop"]]["inputs"]
        loop["mode"] = "simple"
        loop["mode.num_iterations"] = max(1, int(iterations))
        loop["cache_iterations"] = False
        # The official loop carries [conditioning, negative, latent].  Its
        # front-end template leaves the initial latent slot unlinked in some
        # builds; seed it with the empty latent so iteration 2+ can feed the
        # previous sample back into SenseNovaConditioning.
        for node in job.values():
            inputs = node.get("inputs", {})
            if (node.get("class_type") == "CreateList"
                    and "inputs.input0" in inputs and "inputs.input1" in inputs
                    and "inputs.input2" not in inputs):
                inputs["inputs.input2"] = [ids["size"], 0]
                break

    size_node = job[ids["size"]]["inputs"]
    if ids.get("get_size"):
        # Official edit graph: derive the latent size from the resized source
        # image, preserving its aspect ratio and 4MP/32px policy.
        size_node["width"] = [ids["get_size"], 0]
        size_node["height"] = [ids["get_size"], 1]
    else:
        size_node["width"] = width
        size_node["height"] = height

    if ids.get("images"):
        if not images:
            raise HTTPException(status_code=400, detail="an edit request needs at least one reference image")
        if len(images) > max_refs:
            raise HTTPException(status_code=400,
                                detail=f"SenseNova accepts at most {max_refs} reference images")
        first = ids["images"][0]
        job[first]["inputs"]["image"] = images[0]
        ref_inputs = job[ids["ref"]]["inputs"] if ids.get("ref") else {}
        # The official edit graph already wires image_1 through the 4MP and
        # multiple-of-32 resize nodes.  Clone that chain for extra references.
        for idx, name in enumerate(images[1:], 2):
            load_id = f"ref_{idx}_load"
            resize1_id = f"ref_{idx}_resize1"
            resize2_id = f"ref_{idx}_resize2"
            job[load_id] = {"class_type": "LoadImage", "inputs": {"image": name}}
            job[resize1_id] = {
                "class_type": "ResizeImageMaskNode",
                "inputs": {"input": [load_id, 0], "resize_type": "scale total pixels",
                           "resize_type.megapixels": 4.0, "scale_method": "area"},
            }
            job[resize2_id] = {
                "class_type": "ResizeImageMaskNode",
                "inputs": {"input": [resize1_id, 0], "resize_type": "scale to multiple",
                           "resize_type.multiple": 32, "scale_method": "lanczos"},
            }
            ref_inputs[f"images.image_{idx}"] = [resize2_id, 0]
    return job


def build_moss_job(template: dict, ids: dict, *, prompt: str, negative: str,
                   width: int, height: int, seed: int,
                   images: list[str] | None = None,
                   steps: int, cfg: float,
                   sampler_name: str = "er_sde", scheduler: str = "simple",
                   max_refs: int = 4) -> dict:
    """Build a native ComfyUI MOSS-Image SFT graph.

    T2I uses two CLIPTextEncode nodes and EmptyFlux2LatentImage. Edit uses two
    TextEncodeMOSSImageEdit nodes and a LoadImage -> ImageScaleToTotalPixels
    chain; extra reference images get cloned resize chains.
    """
    job = json.loads(json.dumps(template))
    if ids.get("prompt"):
        job[ids["prompt"]]["inputs"][ids.get("prompt_key", "text")] = prompt
    if ids.get("negative"):
        job[ids["negative"]]["inputs"]["text"] = negative or ""
    if ids.get("edit_positive"):
        job[ids["edit_positive"]]["inputs"]["prompt"] = prompt
    if ids.get("edit_negative"):
        job[ids["edit_negative"]]["inputs"]["prompt"] = negative or ""
    for nid in ids.get("samplers", []):
        sampler = job[nid]["inputs"]
        sampler["seed"] = seed
        sampler["steps"] = steps
        sampler["cfg"] = cfg
        sampler["sampler_name"] = sampler_name
        sampler["scheduler"] = scheduler
    size_node = job[ids["size"]]["inputs"] if ids.get("size") else None
    if size_node is not None and not ids.get("get_size"):
        size_node["width"] = width
        size_node["height"] = height
    if ids.get("images"):
        if not images:
            raise HTTPException(status_code=400, detail="a MOSS-Image edit request needs at least one reference image")
        if len(images) > max_refs:
            raise HTTPException(status_code=400,
                                detail=f"MOSS-Image accepts at most {max_refs} reference images")
        job[ids["images"][0]]["inputs"]["image"] = images[0]
        # Reuse the template's first LoadImage -> scale chain.  Clone that
        # chain for additional references and expose image_1..N to both text
        # encoders (the node uses an autogrow image input named "images").
        for idx, name in enumerate(images[1:], 2):
            load_id = f"moss_ref_{idx}_load"
            scale_id = f"moss_ref_{idx}_scale"
            job[load_id] = {"class_type": "LoadImage", "inputs": {"image": name}}
            job[scale_id] = {
                "class_type": "ImageScaleToTotalPixels",
                "inputs": {"image": [load_id, 0], "upscale_method": "lanczos",
                           "megapixels": 1.0, "resolution_steps": 16},
            }
            for enc in (ids.get("edit_positive"), ids.get("edit_negative")):
                if enc:
                    job[enc]["inputs"][f"images.image_{idx}"] = [scale_id, 0]
    return job


def qwen_resolution(width: int, height: int, *, low: int = 1024, high: int = 2048) -> int:
    """Pixel budget for TextEncodeQwenImage21's ``resolution`` input."""
    side = int(round(math.sqrt(max(1, width * height))))
    side = max(low, min(high, side))
    return max(32, side // 32 * 32)


def build_qwen21_job(template: dict, ids: dict, *, prompt: str, negative: str,
                     width: int, height: int, seed: int,
                     images: list[str] | None = None,
                     steps: int, cfg: float, resolution: int = 1024,
                     max_refs: int = 10, custom_size: bool = False) -> dict:
    """Build a native ComfyUI Qwen Image 2.1 graph (base or Turbo)."""
    job = json.loads(json.dumps(template))
    encoder = job[ids["prompt"]]["inputs"]
    encoder["prompt"] = prompt
    encoder["negative_prompt"] = negative or ""
    if "resolution" in encoder:
        encoder["resolution"] = int(resolution)
    if ids.get("size"):
        size_node = job[ids["size"]]["inputs"]
        size_node["width"] = width
        size_node["height"] = height
    # Base graph: KSampler carries steps/cfg.  Turbo graph: CFGGuider carries
    # cfg and SamplerCustomAdvanced consumes a RandomNoise seed + ManualSigmas.
    for nid in ids.get("samplers", []):
        sampler = job[nid]["inputs"]
        sampler["seed"] = seed
        sampler["steps"] = steps
        sampler["cfg"] = cfg
        sampler["denoise"] = 1.0
    for nid in ids.get("cfg_nodes", []):
        job[nid]["inputs"]["cfg"] = cfg
    for nid in ids.get("noise_nodes", []):
        job[nid]["inputs"]["noise_seed"] = seed
    if ids.get("images") is not None and "images" in ids:
        if not images:
            raise HTTPException(status_code=400,
                                detail="a Qwen Image 2.1 edit request needs at least one reference image")
        if len(images) > max_refs:
            raise HTTPException(status_code=400,
                                detail=f"Qwen Image 2.1 accepts at most {max_refs} reference images")
        for key in [k for k in encoder if k.startswith("images.image_")]:
            encoder.pop(key)
        for nid in ids.get("images") or []:
            job.pop(nid, None)
        for idx, name in enumerate(images, 1):
            nid = f"qwen_ref_{idx}"
            job[nid] = {"class_type": "LoadImage", "inputs": {"image": name}}
            encoder[f"images.image_{idx}"] = [nid, 0]
        if ids.get("switch"):
            job[ids["switch"]]["inputs"]["switch"] = bool(custom_size)
    return job


def resolve_profile(model: str | None) -> dict:
    """Route an OpenAI-style model id to a local profile.

    Unknown/non-SenseNova ids intentionally fall back to the historical H3
    profile so existing H3 clients keep working unchanged.
    """
    key = str(model or DEFAULT_MODEL).strip().lower()
    if key in MODEL_PROFILES:
        return MODEL_PROFILES[key]
    if key.startswith("sensenova"):
        if "quality" in key or "50" in key:
            return MODEL_PROFILES.get("sensenova-u1.6-quality", {})
        return MODEL_PROFILES.get("sensenova-u1.6", {})
    return MODEL_PROFILES.get(DEFAULT_MODEL, {})


def _load_profile(name: str, spec: dict) -> dict:
    profile = dict(spec)
    profile["t2i_template"] = None
    profile["edit_template"] = None
    profile["t2i_nodes"] = {}
    profile["edit_nodes"] = {}
    detectors = {
        "sensenova": detect_sensenova_nodes,
        "moss": detect_moss_nodes,
        "krea2": detect_krea2_nodes,
        "krea2-edit": detect_krea2_edit_nodes,
        "qwen21": detect_qwen21_nodes,
    }
    detect = detectors.get(spec["family"], detect_nodes)
    detect_edit = detectors.get(spec.get("edit_family", spec["family"]), detect)
    if spec.get("t2i") and os.path.exists(spec["t2i"]):
        profile["t2i_template"] = json.load(open(spec["t2i"], encoding="utf-8"))
        profile["t2i_nodes"] = detect(profile["t2i_template"], {})
    if spec.get("edit") and os.path.exists(spec["edit"]):
        profile["edit_template"] = json.load(open(spec["edit"], encoding="utf-8"))
        profile["edit_nodes"] = detect_edit(profile["edit_template"], {})
    return profile


def load_profiles() -> None:
    global MODEL_PROFILES
    MODEL_PROFILES = {name: _load_profile(name, dict(spec)) for name, spec in PROFILE_SPECS.items()}
    for name, profile in MODEL_PROFILES.items():
        print(f"[profile] {name}: t2i={'ok' if profile['t2i_template'] else 'missing'} "
              f"edit={'ok' if profile['edit_template'] else 'missing'} "
              f"steps={profile['steps']} cfg={profile['cfg']}", flush=True)


def load_pe_templates() -> None:
    global PE_T2I_TEMPLATE, PE_EDIT_TEMPLATE, MOSS_PE_TEMPLATE, PE_QWEN_T2I_TEMPLATE, PE_QWEN_EDIT_TEMPLATE
    for attr, path in (("PE_T2I_TEMPLATE", PE_T2I_WORKFLOW), ("PE_EDIT_TEMPLATE", PE_EDIT_WORKFLOW),
                       ("MOSS_PE_TEMPLATE", MOSS_PE_WORKFLOW),
                       ("PE_QWEN_T2I_TEMPLATE", PE_QWEN_T2I_WORKFLOW),
                       ("PE_QWEN_EDIT_TEMPLATE", PE_QWEN_EDIT_WORKFLOW)):
        if os.path.exists(path):
            globals()[attr] = json.load(open(path, encoding="utf-8"))
            print(f"[pe] {attr}: {path} ok", flush=True)
        else:
            globals()[attr] = None
            print(f"[pe] {attr}: {path} missing", flush=True)


# --------------------------------------------------------------------------- #
# ComfyUI plumbing
# --------------------------------------------------------------------------- #
async def comfy_post(client: httpx.AsyncClient, path: str, **kw):
    r = await client.post(f"{COMFY}{path}", **kw)
    if r.status_code >= 400:
        raise HTTPException(status_code=502, detail=f"ComfyUI {path} -> {r.status_code}: {r.text[:800]}")
    return r


async def upload_image(data: bytes, filename: str, mime: str = "image/png") -> str:
    async with httpx.AsyncClient(timeout=120) as client:
        r = await client.post(f"{COMFY}/upload/image",
                              files={"image": (filename, data, mime)},
                              data={"overwrite": "true", "type": "input"})
        if r.status_code >= 400:
            raise HTTPException(status_code=502, detail=f"ComfyUI upload failed: {r.text[:300]}")
        return r.json()["name"]


async def run_job(job: dict, timeout: float = DEFAULT_TIMEOUT) -> tuple[bytes, dict]:
    client_id = uuid.uuid4().hex
    async with SEMAPHORE:
        async with httpx.AsyncClient(timeout=httpx.Timeout(60.0, read=timeout)) as client:
            r = await comfy_post(client, "/prompt", json={"prompt": job, "client_id": client_id})
            prompt_id = r.json()["prompt_id"]
            t0 = time.time()
            while True:
                if time.time() - t0 > timeout:
                    raise HTTPException(status_code=504, detail="generation timed out")
                await asyncio.sleep(POLL_SEC)
                h = (await client.get(f"{COMFY}/history/{prompt_id}")).json()
                if prompt_id in h:
                    entry = h[prompt_id]
                    status = entry.get("status", {})
                    if status.get("status_str") == "error":
                        raise HTTPException(status_code=500, detail=f"ComfyUI error: {status}")
                    images = []
                    for out in entry.get("outputs", {}).values():
                        images.extend(out.get("images", []))
                    if not images:
                        raise HTTPException(status_code=500, detail="no image in ComfyUI outputs")
                    img = images[0]
                    params = {"filename": img["filename"],
                              "subfolder": img.get("subfolder", ""),
                              "type": img.get("type", "output")}
                    vr = await client.get(f"{COMFY}/view", params=params)
                    vr.raise_for_status()
                    return vr.content, {"filename": img["filename"],
                                        "subfolder": img.get("subfolder", ""),
                                        "type": img.get("type", "output")}


async def run_text_job(job: dict, timeout: float = DEFAULT_TIMEOUT) -> str:
    """Run a text-producing graph (e.g. SenseNova PE) and return outputs[*].text."""
    client_id = uuid.uuid4().hex
    async with SEMAPHORE:
        async with httpx.AsyncClient(timeout=httpx.Timeout(60.0, read=timeout)) as client:
            r = await comfy_post(client, "/prompt", json={"prompt": job, "client_id": client_id})
            prompt_id = r.json()["prompt_id"]
            t0 = time.time()
            while True:
                if time.time() - t0 > timeout:
                    raise HTTPException(status_code=504, detail="prompt expansion timed out")
                await asyncio.sleep(POLL_SEC)
                h = (await client.get(f"{COMFY}/history/{prompt_id}")).json()
                if prompt_id not in h:
                    continue
                entry = h[prompt_id]
                status = entry.get("status", {})
                if status.get("status_str") == "error":
                    raise HTTPException(status_code=500, detail=f"ComfyUI PE error: {status}")
                texts: list[str] = []
                for out in entry.get("outputs", {}).values():
                    value = out.get("text")
                    if isinstance(value, str) and value.strip():
                        texts.append(value.strip())
                    elif isinstance(value, list):
                        texts.extend(str(v).strip() for v in value if str(v).strip())
                if texts:
                    return texts[0]
                if status.get("completed") or status.get("status_str") == "success":
                    raise HTTPException(status_code=500, detail="no text in ComfyUI PE outputs")


async def expand_prompt(text: str, kind: str = "t2i") -> str:
    if kind == "qwen_t2i":
        template = PE_QWEN_T2I_TEMPLATE
    elif kind == "qwen_edit":
        template = PE_QWEN_EDIT_TEMPLATE
    else:
        template = PE_EDIT_TEMPLATE if kind == "edit" else PE_T2I_TEMPLATE
    if template is None:
        raise HTTPException(status_code=503, detail=f"prompt encoder (PE) workflow for {kind} not loaded")
    job = json.loads(json.dumps(template))
    job["2"]["inputs"]["prompt"] = text
    expanded = await run_text_job(job, timeout=min(DEFAULT_TIMEOUT, 300.0))
    if not expanded.strip():
        raise HTTPException(status_code=500, detail="SenseNova PE returned an empty prompt")
    return expanded.strip()


async def prepare_sensenova_prompt(prompt: str, kind: str = "t2i") -> str:
    """Strip SenseNova's optional directives, expanding with PE on -prompt."""
    clean, _token, _strength, _off = parse_prompt_lora(prompt)
    if not has_prompt_expand(clean):
        return clean
    clean = strip_prompt_expand(clean)
    if not clean:
        raise HTTPException(status_code=400, detail="-prompt requires a non-empty prompt")
    return await expand_prompt(clean, kind)


async def expand_moss_prompt(text: str) -> str:
    if MOSS_PE_TEMPLATE is None:
        raise HTTPException(status_code=503, detail="MOSS-Image prompt enhancer workflow not loaded")
    job = json.loads(json.dumps(MOSS_PE_TEMPLATE))
    job["2"]["inputs"]["prompt"] = text
    expanded = await run_text_job(job, timeout=min(DEFAULT_TIMEOUT, 300.0))
    if not expanded.strip():
        raise HTTPException(status_code=500, detail="MOSS-Image prompt enhancer returned an empty prompt")
    return expanded.strip()


async def prepare_moss_prompt(prompt: str, kind: str = "t2i") -> str:
    """Strip optional directives; expand with MOSS prompt enhancer on -prompt.

    The enhancer is caption-oriented and is intentionally T2I-only: using it
    on an edit prompt would turn the instruction into a standalone caption.
    """
    clean, _token, _strength, _off = parse_prompt_lora(prompt)
    if not has_prompt_expand(clean):
        return clean
    clean = strip_prompt_expand(clean)
    if not clean:
        raise HTTPException(status_code=400, detail="-prompt requires a non-empty prompt")
    if kind == "edit":
        return clean
    return await expand_moss_prompt(clean)


async def prepare_qwen21_prompt(prompt: str, kind: str = "t2i") -> str:
    """Strip Qwen LoRA directives; expand with the official Qwen PE on -prompt."""
    clean, _token, _strength, _off = parse_prompt_lora(prompt)
    if not has_prompt_expand(clean):
        return clean
    clean = strip_prompt_expand(clean)
    if not clean:
        raise HTTPException(status_code=400, detail="-prompt requires a non-empty prompt")
    return await expand_prompt(clean, "qwen_edit" if kind == "edit" else "qwen_t2i")


def image_payload(png: bytes, meta: dict, response_format: str) -> dict:
    if response_format == "url":
        q = httpx.QueryParams({"filename": meta["filename"],
                               "subfolder": meta.get("subfolder", ""),
                               "type": meta.get("type", "output")})
        return {"url": f"{PUBLIC_COMFY}/view?{q}"}
    return {"b64_json": base64.b64encode(png).decode()}


# --------------------------------------------------------------------------- #
# payload logging middleware
# --------------------------------------------------------------------------- #
async def _log_payload(request: Request) -> None:
    if not LOG_PAYLOADS or not request.url.path.startswith("/v1"):
        return
    try:
        ctype = request.headers.get("content-type", "")
        clen = int(request.headers.get("content-length") or 0)
        os.makedirs(LOG_DIR, exist_ok=True)
        line = {"ts": time.strftime("%Y-%m-%dT%H:%M:%S"), "method": request.method,
                "path": request.url.path, "content_type": ctype, "content_length": clen}
        if "json" in ctype and clen <= 2_000_000:
            body = await request.body()
            try:
                line["json"] = json.loads(body.decode("utf-8", "replace"))
            except Exception:
                line["raw"] = body[:2000].decode("utf-8", "replace")
        with open(os.path.join(LOG_DIR, "payloads.log"), "a", encoding="utf-8") as fh:
            fh.write(json.dumps(line, ensure_ascii=False) + "\n")
    except Exception:
        pass


# --------------------------------------------------------------------------- #
# HTTP layer
# --------------------------------------------------------------------------- #
class GenReq(BaseModel):
    prompt: str
    size: str | None = None
    width: int | None = None
    height: int | None = None
    seed: int | None = None
    n: int = Field(default=1, ge=1, le=8)
    response_format: str = "b64_json"
    area: str | None = None            # MiniMax-style 1K/2K/4K tier
    aspect_ratio: str | None = None    # e.g. "16:9"
    output_format: str | None = None   # ignored, we always return PNG
    lora: str | None = None            # e.g. "kook-h3-image-chenxing.safetensors"
    lora_strength: float | None = None
    # tolerated client fields that H3-Image fixes internally:
    model: str | None = None
    steps: int | None = None
    cfg: float | None = None
    cfg_scale: float | None = None
    negative_prompt: str | None = None
    quality: str | None = None


app = FastAPI(title="MiniMax-H3-Image API (ComfyUI backend)")


@app.middleware("http")
async def auth_and_log(request: Request, call_next):
    await _log_payload(request)
    path = request.url.path
    protected = path == "/v1" or path.startswith("/v1/")
    if API_KEY and protected and request.headers.get("authorization", "") != f"Bearer {API_KEY}":
        return JSONResponse(status_code=401, content={"error": "unauthorized"})
    return await call_next(request)


async def object_info() -> dict:
    global _OBJECT_INFO
    if _OBJECT_INFO is None:
        async with httpx.AsyncClient(timeout=60) as c:
            r = await c.get(f"{COMFY}/object_info")
            r.raise_for_status()
            _OBJECT_INFO = r.json()
    return _OBJECT_INFO


def validate_graph(graph: dict, oi: dict) -> tuple[list[str], list[str]]:
    errors: list[str] = []
    warnings: list[str] = []
    if not isinstance(graph, dict) or not graph:
        return ["graph is empty or not an API-format dict {node_id: {class_type, inputs}}"], []
    for nid, node in graph.items():
        if not isinstance(node, dict) or "class_type" not in node:
            errors.append(f"node {nid}: missing class_type (UI workflow JSON is not accepted by /prompt)")
            continue
        ct = node["class_type"]
        info = oi.get(ct)
        if info is None:
            errors.append(f"node {nid}: unknown class_type {ct!r} (not installed in this ComfyUI)")
            continue
        req = info.get("input", {}).get("required", {})
        opt = info.get("input", {}).get("optional", {})
        inputs = node.get("inputs", {}) or {}
        for name in req:
            if name not in inputs:
                spec0 = (req.get(name) or [""])[0]
                if isinstance(spec0, str) and spec0.startswith("COMFY_"):
                    continue   # dynamic/autogrow input, rows are optional
                errors.append(f"node {nid} ({ct}): missing required input {name!r}")
        for name, val in inputs.items():
            spec = req.get(name) or opt.get(name)
            is_link = isinstance(val, list) and len(val) == 2 and isinstance(val[0], str)
            if is_link:
                if val[0] not in graph:
                    errors.append(f"node {nid} ({ct}): input {name!r} links to missing node {val[0]!r}")
                continue
            if spec is None:
                errors.append(f"node {nid} ({ct}): input {name!r} is not defined on this node")
                continue
            typ = spec[0]
            if isinstance(typ, list) and val not in typ:
                errs = f"node {nid} ({ct}): {name}={val!r} not in allowed values {typ[:8]}"
                if name in ("unet_name", "clip_name", "vae_name"):
                    errs += "  <- model file is not in this install (check exact filename)"
                errors.append(errs)

    # ---- semantic checks specific to MiniMax-H3-Image ----
    is_h3_image = any(n.get("class_type") == "MiniMaxH3ImageConditioning" for n in graph.values())
    if is_h3_image:
        for nid, node in graph.items():
            ct = node.get("class_type")
            inp = node.get("inputs", {}) or {}
            if ct == "KSampler":
                steps = inp.get("steps")
                if steps is not None and steps != 6:
                    warnings.append(f"node {nid} (KSampler): steps={steps}; H3-Image is a 6-step PDD model, use 6")
                cfg = inp.get("cfg")
                if cfg is not None and float(cfg) != 1.0:
                    warnings.append(f"node {nid} (KSampler): cfg={cfg}; H3-Image is CFG-distilled, use 1.0")
                sampler = inp.get("sampler_name")
                if sampler is not None and sampler not in ("euler",):
                    warnings.append(f"node {nid} (KSampler): sampler={sampler}; official template uses euler + simple")
                sched = inp.get("scheduler")
                if sched is not None and sched not in ("simple",):
                    warnings.append(f"node {nid} (KSampler): scheduler={sched}; official template uses simple")
            if ct in ("CLIPTextEncode", "ConditioningConcat"):
                warnings.append(f"node {nid} ({ct}): H3-Image has no negative prompt / CFG; this node is not needed")
            if ct == "MiniMaxH3ImageConditioning":
                w, h = inp.get("width"), inp.get("height")
                for label, v in (("width", w), ("height", h)):
                    if isinstance(v, int) and v and v % 32:
                        warnings.append(f"node {nid}: {label}={v} is not a multiple of 32")
                if isinstance(w, int) and isinstance(h, int) and w and h and not (4_190_000 <= w * h <= 21_000_000):
                    warnings.append(f"node {nid}: canvas {w}x{h} = {w*h/1e6:.2f} MP; H3-Image works at 4-20 MP")
                refs = [k for k in inp if k.startswith("images.image_")]
                if len(refs) > 16:
                    warnings.append(f"node {nid}: {len(refs)} reference images wired; the model spec is 16")
    return errors, warnings


# --------------------------------------------------------------------------- #
# idle VRAM management
# --------------------------------------------------------------------------- #
def mark_activity() -> None:
    global LAST_ACTIVITY
    LAST_ACTIVITY = time.time()


async def comfy_stats(timeout: float = 8) -> dict | None:
    try:
        async with httpx.AsyncClient(timeout=timeout) as c:
            r = await c.get(f"{COMFY}/system_stats")
            r.raise_for_status()
            return r.json()
    except Exception:
        return None


def vram_used_mb(stats: dict | None) -> float:
    try:
        dev = (stats or {}).get("devices", [])[0]
        return max(0.0, (float(dev["vram_total"]) - float(dev["vram_free"])) / 1048576.0)
    except Exception:
        return 0.0


async def queue_running() -> bool:
    try:
        async with httpx.AsyncClient(timeout=5) as c:
            q = (await c.get(f"{COMFY}/queue")).json()
        return bool(q.get("queue_running"))
    except Exception:
        return False


async def comfy_unload() -> bool:
    """Ask ComfyUI to drop every model from VRAM; the next prompt reloads them on demand."""
    try:
        async with httpx.AsyncClient(timeout=15) as c:
            r = await c.post(f"{COMFY}/free", json={"unload_models": True, "free_memory": True})
        return r.status_code == 200
    except Exception:
        return False


async def latest_prompt_id() -> str | None:
    try:
        async with httpx.AsyncClient(timeout=5) as c:
            r = await c.get(f"{COMFY}/history", params={"max_items": 1})
            r.raise_for_status()
            data = r.json()
        return next(iter(data), None) if isinstance(data, dict) else None
    except Exception:
        return None


async def idle_watchdog() -> None:
    global LAST_HISTORY_ID
    while True:
        try:
            await asyncio.sleep(30)
            if not IDLE_UNLOAD_ENABLED:
                continue
            if await queue_running():
                mark_activity()
                continue
            # a prompt run directly in ComfyUI (not through this API) also resets the timer
            pid = await latest_prompt_id()
            if pid is not None and pid != LAST_HISTORY_ID:
                LAST_HISTORY_ID = pid
                mark_activity()
                continue
            stats = await comfy_stats()
            if vram_used_mb(stats) < LOADED_VRAM_MB:
                continue
            idle_for = time.time() - LAST_ACTIVITY
            if idle_for < IDLE_UNLOAD_SECONDS:
                continue
            ok = await comfy_unload()
            mark_activity()
            print(f"[idle] unloaded models after {int(idle_for)}s idle (ok={ok})", flush=True)
        except asyncio.CancelledError:
            raise
        except Exception as exc:  # noqa: BLE001
            print(f"[idle] watchdog error: {exc}", flush=True)


@app.on_event("startup")
async def _startup_watchdog() -> None:
    global LAST_HISTORY_ID
    LAST_HISTORY_ID = await latest_prompt_id()
    app.state.watchdog = asyncio.create_task(idle_watchdog())
    print(f"[idle] auto-unload {'on' if IDLE_UNLOAD_ENABLED else 'off'}: "
          f"{IDLE_UNLOAD_SECONDS}s idle, loaded if VRAM >= {int(LOADED_VRAM_MB)}MB", flush=True)


@app.on_event("shutdown")
async def _shutdown_watchdog() -> None:
    task = getattr(app.state, "watchdog", None)
    if task is not None:
        task.cancel()


@app.get("/health")
async def health():
    stats, ok = None, False
    async with httpx.AsyncClient(timeout=10) as c:
        try:
            stats = (await c.get(f"{COMFY}/system_stats")).json()
            ok = True
        except Exception as exc:  # noqa: BLE001
            stats = {"error": str(exc)}
    used = vram_used_mb(stats if ok else None)
    return {"ok": ok, "comfyui": COMFY, "system": stats,
            "default_model": DEFAULT_MODEL,
            "backends": {"t2i": T2I_TEMPLATE is not None, "edit": EDIT_TEMPLATE is not None,
                         "pe_t2i": PE_T2I_TEMPLATE is not None,
                         "pe_edit": PE_EDIT_TEMPLATE is not None,
                         "pe_qwen_t2i": PE_QWEN_T2I_TEMPLATE is not None,
                         "pe_qwen_edit": PE_QWEN_EDIT_TEMPLATE is not None},
            "models": {name: {"label": p.get("label", name),
                              "family": p.get("family", "minimax"),
                              "t2i": p.get("t2i_template") is not None,
                              "edit": p.get("edit_template") is not None}
                       for name, p in MODEL_PROFILES.items()
                       if p.get("t2i_template") is not None or p.get("edit_template") is not None},
            "idle": {"enabled": IDLE_UNLOAD_ENABLED, "after": IDLE_UNLOAD_SECONDS,
                     "seconds": int(max(0.0, time.time() - LAST_ACTIVITY)),
                     "last_activity": int(LAST_ACTIVITY),
                     "loaded": used >= LOADED_VRAM_MB,
                     "vram_used_mb": round(used, 1)}}


@app.get("/v1/models")
async def models():
    data = []
    for name, p in MODEL_PROFILES.items():
        if p.get("t2i_template") is None and p.get("edit_template") is None:
            continue
        data.append({"id": name, "object": "model", "owned_by": "local"})
    return {"object": "list", "data": data}


@app.post("/v1/debug/validate-workflow")
async def validate_workflow(request: Request):
    """Validate an API-format ComfyUI graph without running it."""
    body = await request.json()
    graph = body.get("prompt", body)
    oi = await object_info()
    errors, warnings = validate_graph(graph, oi)
    return {"ok": not errors, "errors": errors, "warnings": warnings, "nodes": len(graph)}


@app.post("/v1/images/generations")
async def generations(req: GenReq):
    mark_activity()
    profile = resolve_profile(req.model)
    if profile.get("t2i_template") is None:
        raise HTTPException(status_code=503,
                            detail=f"t2i workflow not loaded for {req.model or DEFAULT_MODEL}")
    allowed_loras = loras_for_profile(profile, await available_loras())
    if profile.get("family") == "qwen21":
        prompt_text = await prepare_qwen21_prompt(req.prompt, "t2i")
        use_loras = None
    elif profile.get("family") == "sensenova":
        # SenseNova profiles have fixed sampling/LoRA; prompt-embedded H3
        # LoRA directives are stripped rather than resolved against H3 files.
        prompt_text = await prepare_sensenova_prompt(req.prompt, "t2i")
        use_loras = None
    elif profile.get("family") == "moss":
        # MOSS-Image can optionally use its own prompt enhancer on -prompt.
        prompt_text = await prepare_moss_prompt(req.prompt)
        use_loras = None
    else:
        prompt_text, dir_loras, _dir_off = await apply_prompt_loras(
            req.prompt, allowed_loras)
        if req.lora is not None:
            lora_info = resolve_lora(req.lora, req.lora_strength)
            use_loras = [lora_info] if lora_info is not None else []
        else:
            use_loras = dir_loras
    area = req.area
    size = req.size or (f"{req.width}x{req.height}" if req.width and req.height else None)
    hint = (req.model or "").lower()          # e.g. model "minimax-h3-image-4k" -> area 4K
    if profile.get("family") == "minimax" and area is None and str(size or "").strip().lower() in ("", "auto", "none"):
        for token, tier in (("4k", "4K"), ("1k", "1K"), ("2k", "2K")):
            if token in hint:
                area = tier
                break
    if ((profile.get("official") or profile.get("family") in ("moss", "qwen21"))
            and not area and not req.aspect_ratio
            and str(size or "").strip().lower() in ("", "auto", "none")):
        size = profile.get("default_size")
    w, h = resolve_size(size, area, req.aspect_ratio,
                        min_area=profile.get("min_area", MIN_AREA),
                        max_area=profile.get("max_area", MAX_AREA),
                        max_side=profile.get("max_side"))
    if use_loras:
        for lora_name, _strength in use_loras:
            if lora_name not in allowed_loras:
                raise HTTPException(status_code=400,
                                    detail={"error": "LoRA not compatible with this model",
                                            "requested": lora_name,
                                            "available": allowed_loras})
    seed = req.seed if req.seed is not None else int(time.time() * 1000) % (2**31)
    results = []
    for i in range(req.n):
        if profile.get("family") == "qwen21":
            job = build_qwen21_job(
                profile["t2i_template"], profile["t2i_nodes"],
                prompt=prompt_text, negative=req.negative_prompt or "",
                width=w, height=h, seed=seed + i,
                steps=profile["steps"], cfg=profile["cfg"],
                resolution=qwen_resolution(w, h))
        elif profile.get("family") == "sensenova":
            if profile.get("official"):
                job = build_sensenova_official_job(
                    profile["t2i_template"], profile["t2i_nodes"],
                    prompt=prompt_text, negative=req.negative_prompt or "",
                    width=w, height=h, seed=seed + i,
                    steps=profile["steps"], cfg=profile["cfg"],
                    max_refs=profile.get("max_refs", 5),
                    iterations=profile.get("iterations", 5),
                    turbo=profile.get("turbo", True))
            else:
                job = build_sensenova_job(profile["t2i_template"], profile["t2i_nodes"],
                                          prompt=prompt_text, negative=req.negative_prompt or "",
                                          width=w, height=h, seed=seed + i,
                                          steps=profile["steps"], cfg=profile["cfg"],
                                          max_refs=profile.get("max_refs", 4))
        elif profile.get("family") == "moss":
            job = build_moss_job(profile["t2i_template"], profile["t2i_nodes"],
                                 prompt=prompt_text, negative=req.negative_prompt or "",
                                 width=w, height=h, seed=seed + i,
                                 steps=profile["steps"], cfg=profile["cfg"],
                                 sampler_name=profile.get("sampler", "er_sde"),
                                 scheduler=profile.get("scheduler", "simple"),
                                 max_refs=profile.get("max_refs", 4))
        else:
            job = build_job(profile["t2i_template"], profile["t2i_nodes"],
                            prompt=prompt_text, width=w, height=h,
                            seed=seed + i, loras=use_loras,
                            allowed_loras=allowed_loras)
        png, meta = await run_job(job)
        mark_activity()
        item = {"revised_prompt": prompt_text, "seed": seed + i}
        item.update(image_payload(png, meta, req.response_format))
        results.append(item)
    return {"created": int(time.time()), "data": results}


@app.post("/v1/images/edits")
async def edits(request: Request):
    """Tolerant edit endpoint: multipart or JSON, any common image field naming."""
    mark_activity()
    ctype = request.headers.get("content-type", "")
    blobs: list[tuple[str, bytes, str]] = []
    prompt = size = None
    area = aspect_ratio = lora = lora_strength = None
    seed = None
    response_format = "b64_json"
    model = None
    negative_prompt = None

    if "application/json" in ctype:
        data = await request.json()
        prompt = data.get("prompt") or data.get("text")
        model = data.get("model")
        negative_prompt = data.get("negative_prompt")
        size = data.get("size") or (f"{data.get('width')}x{data.get('height')}"
                                    if data.get("width") and data.get("height") else None)
        seed = data.get("seed")
        area = data.get("area")
        aspect_ratio = data.get("aspect_ratio")
        lora = data.get("lora")
        lora_strength = data.get("lora_strength")
        response_format = data.get("response_format", "b64_json")
        imgs = data.get("images") or data.get("image") or []
        if isinstance(imgs, (str, bytes)):
            imgs = [imgs]
        for idx, item in enumerate(imgs, 1):
            if isinstance(item, dict):
                raw = (item.get("image_url") or item.get("b64_json") or item.get("base64")
                       or item.get("data") or item.get("url") or "")
                if isinstance(raw, dict):
                    raw = raw.get("url") or raw.get("b64_json") or ""
                mime = item.get("mime_type", "image/png")
                name = item.get("filename", f"ref{idx}.png")
            else:
                raw, mime, name = item, "image/png", f"ref{idx}.png"
            if not isinstance(raw, str):
                continue
            if raw.startswith(("http://", "https://")):
                async with httpx.AsyncClient(timeout=60) as c:
                    blobs.append((name, (await c.get(raw)).content, mime))
                continue
            if raw.startswith("data:"):
                head, _, b64 = raw.partition(",")
                mime = head[5:].split(";")[0] or mime
                raw = b64
            try:
                blobs.append((name, base64.b64decode(raw), mime))
            except Exception:
                raise HTTPException(status_code=400, detail=f"image {idx} is not valid base64")
    else:
        form = await request.form()
        prompt = form.get("prompt") or form.get("text")
        model = form.get("model")
        negative_prompt = form.get("negative_prompt")
        size = form.get("size")
        if not size and form.get("width") and form.get("height"):
            size = f"{form.get('width')}x{form.get('height')}"
        seed = form.get("seed")
        area = form.get("area")
        aspect_ratio = form.get("aspect_ratio")
        lora = form.get("lora")
        lora_strength = form.get("lora_strength")
        response_format = str(form.get("response_format") or "b64_json")
        for key, val in form.multi_items():
            if hasattr(val, "filename") and val.filename:
                blobs.append((val.filename, await val.read(), val.content_type or "image/png"))
        if not blobs:  # some clients post base64 fields instead of files
            for key in ("image", "images", "image_base64"):
                for raw in form.getlist(key):
                    if isinstance(raw, str) and raw:
                        txt = raw.split(",", 1)[1] if raw.startswith("data:") else raw
                        try:
                            blobs.append((f"ref{len(blobs)+1}.png", base64.b64decode(txt), "image/png"))
                        except Exception:
                            pass

    if not prompt:
        raise HTTPException(status_code=400, detail="missing prompt")
    profile = resolve_profile(model)
    if profile.get("edit_template") is None:
        raise HTTPException(status_code=503,
                            detail=f"edit workflow not loaded for {model or DEFAULT_MODEL}")
    allowed_loras = loras_for_profile(profile, await available_loras())
    if profile.get("family") == "qwen21":
        prompt = await prepare_qwen21_prompt(str(prompt), "edit")
        use_loras = None
    elif profile.get("family") == "sensenova":
        prompt = await prepare_sensenova_prompt(str(prompt), "edit")
        use_loras = None
    elif profile.get("family") == "moss":
        prompt = await prepare_moss_prompt(str(prompt), kind="edit")
        use_loras = None
    else:
        prompt, dir_loras, _dir_off = await apply_prompt_loras(
            str(prompt), allowed_loras)
        if lora is not None:
            lora_info = resolve_lora(lora, lora_strength)
            use_loras = [lora_info] if lora_info is not None else []
        else:
            use_loras = dir_loras
    if not blobs:
        raise HTTPException(status_code=400, detail="missing image (send image / images / image[] / file fields)")
    max_refs = int(profile.get("max_refs", MAX_REFS))
    if len(blobs) > max_refs:
        raise HTTPException(status_code=400,
                            detail=f"{profile.get('label', 'model')} accepts at most {max_refs} reference images")

    if use_loras:
        for lora_name, _strength in use_loras:
            if lora_name not in allowed_loras:
                raise HTTPException(status_code=400,
                                    detail={"error": "LoRA not compatible with this model",
                                            "requested": lora_name,
                                            "available": allowed_loras})
    w, h = resolve_size(size, area, aspect_ratio,
                        min_area=profile.get("min_area", MIN_AREA),
                        max_area=profile.get("max_area", MAX_AREA),
                        max_side=profile.get("max_side"))
    names = []
    for name, data, mime in blobs:
        names.append(await upload_image(data, name, mime))
    seed = int(seed) if seed is not None else int(time.time() * 1000) % (2**31)
    if profile.get("family") == "qwen21":
        job = build_qwen21_job(
            profile["edit_template"], profile["edit_nodes"],
            prompt=prompt, negative=negative_prompt or "",
            width=w, height=h, seed=seed, images=names,
            steps=profile.get("edit_steps", profile["steps"]),
            cfg=profile.get("edit_cfg", profile["cfg"]),
            resolution=qwen_resolution(w, h),
            max_refs=max_refs)
    elif profile.get("family") == "sensenova":
        if profile.get("official"):
            job = build_sensenova_official_job(
                profile["edit_template"], profile["edit_nodes"],
                prompt=prompt, negative=negative_prompt or "",
                width=w, height=h, seed=seed, images=names,
                steps=profile["steps"], cfg=profile["cfg"],
                max_refs=max_refs,
                iterations=profile.get("iterations", 5),
                turbo=profile.get("turbo", True))
        else:
            job = build_sensenova_job(profile["edit_template"], profile["edit_nodes"],
                                      prompt=prompt, negative=negative_prompt or "",
                                      width=w, height=h, seed=seed, images=names,
                                      steps=profile["steps"], cfg=profile["cfg"],
                                      max_refs=max_refs)
    elif profile.get("family") == "moss":
        job = build_moss_job(profile["edit_template"], profile["edit_nodes"],
                             prompt=prompt, negative=negative_prompt or "",
                             width=w, height=h, seed=seed, images=names,
                             steps=profile.get("edit_steps", profile["steps"]),
                             cfg=profile.get("edit_cfg", profile["cfg"]),
                             sampler_name=profile.get("edit_sampler", "euler"),
                             scheduler=profile.get("edit_scheduler", "normal"),
                             max_refs=max_refs)
    elif profile.get("edit_family") == "krea2-edit":
        job = build_krea2_edit_job(profile["edit_template"], profile["edit_nodes"],
                                   prompt=prompt, negative=negative_prompt or "",
                                   width=w, height=h, seed=seed, images=names,
                                   steps=profile.get("edit_steps", profile["steps"]),
                                   cfg=profile.get("edit_cfg", profile["cfg"]),
                                   loras=use_loras, allowed_loras=allowed_loras)
    else:
        job = build_job(profile["edit_template"], profile["edit_nodes"],
                        prompt=prompt, width=w, height=h, seed=seed,
                        images=names, loras=use_loras,
                        allowed_loras=allowed_loras)
    png, meta = await run_job(job)
    mark_activity()
    item = {"seed": seed, "references": len(names)}
    item.update(image_payload(png, meta, response_format))
    return {"created": int(time.time()), "data": [item]}


@app.get("/v1/debug/lora")
async def lora_status(model: str | None = None):
    st = load_lora_state()
    all_loras = await available_loras()
    profile = resolve_profile(model) if model else None
    available = loras_for_profile(profile, all_loras) if profile else all_loras
    groups = group_loras(all_loras)
    return {"state": st, "available": available, "groups": groups,
            "scope": (profile or {}).get("label", "all") if profile else "all",
            "group_labels": LORA_GROUP_LABELS}


@app.post("/v1/debug/lora")
async def lora_set(request: Request):
    body = await request.json()
    st = load_lora_state()
    if "name" in body:
        name = body.get("name")
        if name in (None, "", "none", "off"):
            st["name"] = None
            st["enabled"] = False
        else:
            all_loras = await available_loras()
            profile = resolve_profile(body.get("model") or DEFAULT_MODEL)
            loras = loras_for_profile(profile, all_loras)
            if name not in loras:
                raise HTTPException(status_code=400,
                                    detail={"error": "LoRA not compatible with this model",
                                            "requested": name, "available": loras})
            st["name"] = name
            st["enabled"] = bool(body.get("enabled", True))
    if "enabled" in body:
        st["enabled"] = bool(body["enabled"])
    if "strength" in body:
        st["strength"] = float(body["strength"])
    save_lora_state(st)
    return {"ok": True, "state": st}


@app.post("/v1/debug/unload")
async def debug_unload():
    """Free the VRAM held by ComfyUI models; the next generation reloads them automatically."""
    if SEMAPHORE.locked():
        raise HTTPException(status_code=409, detail="a generation is running")
    if await queue_running():
        raise HTTPException(status_code=409, detail="ComfyUI queue is busy")
    ok = await comfy_unload()
    mark_activity()
    return {"ok": ok}


def main() -> None:
    global ARGS, T2I_TEMPLATE, EDIT_TEMPLATE, SEMAPHORE, T2I_NODES, EDIT_NODES, MODEL_PROFILES
    p = argparse.ArgumentParser()
    p.add_argument("--t2i-workflow", default="workflows/minimax_h3_t2i_api.json")
    p.add_argument("--edit-workflow", default="workflows/minimax_h3_image_edit_api.json")
    p.add_argument("--host", default="0.0.0.0")
    p.add_argument("--port", type=int, default=8000)
    for name in ("prompt", "size", "seed", "save", "image"):
        p.add_argument(f"--{name}-node", default=None)
    ARGS = p.parse_args()
    SEMAPHORE = asyncio.Semaphore(int(os.environ.get("MAX_CONCURRENCY", "1")))
    override = {k: getattr(ARGS, f"{k}_node") for k in ("prompt", "size", "seed", "save", "image")}
    PROFILE_SPECS["minimax-h3-image"]["t2i"] = ARGS.t2i_workflow
    PROFILE_SPECS["minimax-h3-image"]["edit"] = ARGS.edit_workflow
    load_profiles()
    load_pe_templates()
    h3 = MODEL_PROFILES.get("minimax-h3-image", {})
    T2I_TEMPLATE = h3.get("t2i_template")
    EDIT_TEMPLATE = h3.get("edit_template")
    T2I_NODES = h3.get("t2i_nodes", {})
    EDIT_NODES = h3.get("edit_nodes", {})
    if any(override.values()):
        if T2I_TEMPLATE is not None:
            T2I_NODES = detect_nodes(T2I_TEMPLATE, override)
        if EDIT_TEMPLATE is not None:
            EDIT_NODES = detect_nodes(EDIT_TEMPLATE, override)
    print(f"comfy={COMFY} t2i={ARGS.t2i_workflow} edit={ARGS.edit_workflow} "
          f"t2i_nodes={T2I_NODES} edit_nodes={EDIT_NODES} log_payloads={LOG_PAYLOADS}", flush=True)
    uvicorn.run(app, host=ARGS.host, port=ARGS.port, log_level="info")


if __name__ == "__main__":
    main()
