#!/usr/bin/env python3
"""VQVideo RVQ encoder used by the v0.7.4 Unity Editor extension.

- Spatial residual vector quantization with 4/8/12/16 stages.
- Up to four index bytes per pixel-block are stored in RGBA; additional
  stage groups are placed in four quadrants of the same per-frame tile.
- Per-frame PSNR is summarized in the conversion log; no CSV report is generated.
- Audio extraction and playback prefab generation are handled by the Unity Editor extension.
- No temporal/motion compensation in this version.
"""
import argparse
import json
import math
import random
import subprocess
import sys
from pathlib import Path

# Unity reads the redirected process streams as UTF-8. Force the Python side
# to use the same encoding regardless of the Windows console/system code page.
for _stream in (sys.stdout, sys.stderr):
    _reconfigure = getattr(_stream, "reconfigure", None)
    if callable(_reconfigure):
        _reconfigure(encoding="utf-8", errors="replace")

import numpy as np
import torch


def emit(message):
    print(message, flush=True)


def read_exact(stream, size):
    buf = bytearray(size)
    view = memoryview(buf)
    pos = 0
    while pos < size:
        n = stream.readinto(view[pos:])
        if not n:
            if pos == 0:
                return None
            raise RuntimeError(f"Unexpected end of ffmpeg stream ({pos}/{size} bytes)")
        pos += n
    return buf


def ffmpeg_process(ffmpeg, input_path, width, height, fps):
    filters = []
    if fps > 0:
        filters.append(f"fps={fps:.12g}")
    filters.append(f"scale={width}:{height}:flags=lanczos")
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-i", input_path,
           "-map", "0:v:0", "-an", "-sn", "-dn", "-vf", ",".join(filters),
           "-fps_mode", "cfr" if fps > 0 else "passthrough",
           "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"]
    return subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=4 * 1024 * 1024)


def iter_frames(ffmpeg, input_path, width, height, fps):
    proc = ffmpeg_process(ffmpeg, input_path, width, height, fps)
    frame_bytes = width * height * 3
    frame_index = 0
    try:
        while True:
            raw = read_exact(proc.stdout, frame_bytes)
            if raw is None:
                break
            frame = np.frombuffer(raw, dtype=np.uint8).reshape(height, width, 3)
            # Unity raw texture storage is bottom-row first.
            frame = np.ascontiguousarray(frame[::-1, :, :])
            yield frame_index, frame
            frame_index += 1
        proc.stdout.close()
        stderr = proc.stderr.read().decode("utf-8", errors="replace")
        code = proc.wait()
        if code != 0:
            raise RuntimeError(f"ffmpeg failed ({code}): {stderr[-4000:]}")
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait()


def patch_tensor(frame_tensor, block_size, grid_h, grid_w):
    return frame_tensor.view(grid_h, block_size, grid_w, block_size, 3).permute(0, 2, 1, 3, 4).reshape(-1, block_size * block_size * 3)


def kmeans(x, k, iterations, device, stage_name, seed_offset, total_stages):
    n = x.shape[0]
    if n < k:
        raise RuntimeError(f"Training sample count ({n}) is smaller than codebook size ({k})")
    gen = torch.Generator(device=device)
    gen.manual_seed(1337 + seed_offset)
    centers = x[torch.randperm(n, generator=gen, device=device)[:k]].clone()
    for it in range(iterations):
        x2 = (x * x).sum(dim=1, keepdim=True)
        c2 = (centers * centers).sum(dim=1).unsqueeze(0)
        distances = (x2 + c2 - 2.0 * torch.matmul(x, centers.t())).clamp_min_(0.0)
        labels = torch.argmin(distances, dim=1)
        sums = torch.zeros_like(centers)
        sums.index_add_(0, labels, x)
        counts = torch.bincount(labels, minlength=k).to(dtype=x.dtype).unsqueeze(1)
        updated = sums / counts.clamp_min(1.0)
        empty = counts.squeeze(1) == 0
        if torch.any(empty):
            replacements = torch.randperm(n, generator=gen, device=device)[:int(empty.sum().item())]
            updated[empty] = x[replacements]
        centers = updated
        emit(f"LOG|RVQ第{stage_name}段階：k-means {it + 1}/{iterations} 回")
        stage_progress = (stage_name - 1) + (it + 1) / iterations
        emit(f"PROGRESS|training|{stage_progress:.6f}|{total_stages}|コードブック学習：第{stage_name}/{total_stages}段階、反復 {it + 1}/{iterations}")
    return centers


def assign_codes(x, centers):
    x2 = (x * x).sum(dim=1, keepdim=True)
    c2 = (centers * centers).sum(dim=1).unsqueeze(0)
    distances = (x2 + c2 - 2.0 * torch.matmul(x, centers.t())).clamp_min_(0.0)
    labels = torch.argmin(distances, dim=1)
    return labels, centers[labels]


def save_codebook(centers, stage, output_dir, block_size):
    arr = centers.detach().float().cpu().numpy().reshape(256, block_size, block_size, 3)
    rgba = np.zeros((256, block_size, block_size, 4), dtype=np.uint8)
    if stage == 0:
        rgb = np.clip(np.rint(arr * 255.0), 0, 255).astype(np.uint8)
        scales = np.zeros(3, dtype=np.float32)
        decoded = rgb.astype(np.float32) / 255.0
    else:
        scales = np.max(np.abs(arr), axis=(0, 1, 2)).astype(np.float32)
        scales = np.maximum(scales, 1.0 / 255.0)
        rgb = np.clip(np.rint(arr / scales.reshape(1, 1, 1, 3) * 127.0 + 128.0), 0, 255).astype(np.uint8)
        decoded = ((rgb.astype(np.float32) - 128.0) / 127.0) * scales.reshape(1, 1, 1, 3)
    rgba[..., :3] = rgb
    rgba[..., 3] = 255
    (Path(output_dir) / f"codebook_stage_{stage:02d}.bin").write_bytes(rgba.tobytes(order="C"))
    decoded_tensor = torch.from_numpy(decoded.reshape(256, -1)).to(device=centers.device, dtype=centers.dtype)
    return [float(v) for v in scales], decoded_tensor


def srgb_to_linear(frame_u8, device):
    frame = torch.from_numpy(frame_u8).to(device=device, dtype=torch.float32).div_(255.0)
    return torch.where(frame <= 0.04045, frame / 12.92, torch.pow((frame + 0.055) / 1.055, 2.4))


def build_atlas_layout(frame_count, grid_w, grid_h, groups, max_texture_size):
    # 1 group: 1x1; 2 groups: 2x1; 3-4 groups: 2x2 per frame tile.
    plane_cols = 1 if groups == 1 else 2
    plane_rows = 1 if groups <= 2 else 2
    tile_w, tile_h = grid_w * plane_cols, grid_h * plane_rows
    max_cols = max_texture_size // tile_w
    max_rows = max_texture_size // tile_h
    if max_cols < 1 or max_rows < 1:
        raise RuntimeError(f"Frame tile {tile_w}x{tile_h} exceeds maximum texture dimension {max_texture_size}")
    capacity = max_cols * max_rows
    atlas_count = math.ceil(frame_count / capacity)
    frames_target = math.ceil(frame_count / atlas_count)
    atlas_cols = min(max_cols, max(1, math.ceil(math.sqrt(frames_target * tile_h / tile_w))))
    atlas_rows = math.ceil(frames_target / atlas_cols)
    if atlas_rows > max_rows:
        atlas_cols = max_cols
        atlas_rows = math.ceil(frames_target / atlas_cols)
    if atlas_rows > max_rows:
        raise RuntimeError("Could not fit index atlas within maximum texture dimensions")
    frames_per_atlas = atlas_cols * atlas_rows
    return {
        "groups": groups, "planeColumns": plane_cols, "planeRows": plane_rows,
        "tileWidth": tile_w, "tileHeight": tile_h,
        "atlasCount": atlas_count, "atlasColumns": atlas_cols, "atlasRows": atlas_rows,
        "atlasWidth": atlas_cols * tile_w, "atlasHeight": atlas_rows * tile_h,
        "framesPerAtlas": frames_per_atlas,
    }


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--device", choices=("auto", "cuda", "cpu"), default="auto",
                        help="Execution device: auto, cuda, or cpu")
    parser.add_argument("--width", type=int, required=True)
    parser.add_argument("--height", type=int, required=True)
    parser.add_argument("--fps", type=float, default=0.0, help="0 preserves source frame sequence/rate")
    parser.add_argument("--source-fps", type=float, default=30.0)
    parser.add_argument("--block-size", type=int, default=4)
    parser.add_argument("--stages", type=int, default=8, choices=(4, 8, 12, 16))
    parser.add_argument("--codes", type=int, default=256)
    parser.add_argument("--samples-per-frame", type=int, default=256)
    parser.add_argument("--max-training-samples", type=int, default=200000)
    parser.add_argument("--kmeans-iterations", type=int, default=20)
    parser.add_argument("--max-atlases", type=int, default=4)
    parser.add_argument("--expected-frames", type=int, default=0,
                        help="Approximate frame count for progress reporting")
    parser.add_argument("--seed", type=int, default=1337)
    args = parser.parse_args()

    if args.width <= 0 or args.height <= 0 or args.block_size not in (2, 4, 8, 16, 32):
        raise ValueError("Invalid dimensions or block-size (supported: 2, 4, 8, 16, 32)")
    if args.width % args.block_size or args.height % args.block_size:
        raise ValueError(f"Output dimensions must be divisible by block size {args.block_size}")
    if args.codes != 256:
        raise ValueError("This shader expects exactly 256 codewords per stage")
    if args.fps < 0 or args.fps > 60:
        raise ValueError("FPS must be 0 (source) or between 1 and 60")
    if args.source_fps <= 0:
        raise ValueError("Source FPS must be positive")

    output_fps = args.source_fps if args.fps == 0 else args.fps
    random.seed(args.seed)
    np.random.seed(args.seed)
    torch.manual_seed(args.seed)
    cuda_available = args.device != "cpu" and torch.cuda.is_available()
    if args.device == "cuda":
        if not cuda_available:
            raise RuntimeError("CUDA was requested, but torch.cuda.is_available() is False")
        torch.cuda.manual_seed_all(args.seed)
        torch.backends.cuda.matmul.allow_tf32 = True
        device = torch.device("cuda")
    elif args.device == "cpu":
        device = torch.device("cpu")
    elif cuda_available:
        torch.cuda.manual_seed_all(args.seed)
        torch.backends.cuda.matmul.allow_tf32 = True
        device = torch.device("cuda")
    else:
        device = torch.device("cpu")
    torch.set_grad_enabled(False)

    output_dir = Path(args.output)
    output_dir.mkdir(parents=True, exist_ok=True)
    grid_h, grid_w = args.height // args.block_size, args.width // args.block_size
    block_count = grid_h * grid_w
    dims = args.block_size * args.block_size * 3
    max_samples = min(args.max_training_samples, max(args.codes, 30_000_000 // max(dims, 1)))
    max_samples = max(args.codes, max_samples)
    groups = args.stages // 4

    emit(f"LOG|実行デバイス：{device}、PyTorch={torch.__version__}、入力FPS={args.source_fps:.9g}、出力FPS={output_fps:.9g}")
    emit(f"LOG|ブロック={args.block_size}×{args.block_size}、RVQ={args.stages}段階、グループ={groups}、理論データレート={args.stages * 8 / (args.block_size * args.block_size):.4f} bit/画素")
    progress_frame_total = max(1, args.expected_frames)
    emit(f"PROGRESS|sampling|0|{progress_frame_total}|学習用フレームを読み込んでいます")

    rng = np.random.default_rng(args.seed)
    sample_pool = np.empty((max_samples, dims), dtype=np.uint8)
    sample_count = seen_samples = frame_count = 0
    for frame_index, frame in iter_frames(args.ffmpeg, args.input, args.width, args.height, args.fps):
        blocks = frame.reshape(grid_h, args.block_size, grid_w, args.block_size, 3).transpose(0, 2, 1, 3, 4).reshape(block_count, dims)
        take = min(args.samples_per_frame, block_count)
        chosen = rng.choice(block_count, size=take, replace=False)
        for patch in blocks[chosen]:
            seen_samples += 1
            if sample_count < max_samples:
                sample_pool[sample_count] = patch
                sample_count += 1
            else:
                slot = int(rng.integers(0, seen_samples))
                if slot < max_samples:
                    sample_pool[slot] = patch
        frame_count += 1
        if frame_count % 30 == 0:
            emit(f"PROGRESS|sampling|{frame_count}|{progress_frame_total}|フレーム解析中（{frame_count} フレーム、学習サンプル {sample_count} 個）")
    if frame_count < 1:
        raise RuntimeError("ffmpeg produced no video frames")
    emit(f"PROGRESS|sampling|{frame_count}|{max(progress_frame_total, frame_count)}|フレーム解析完了（{frame_count} フレーム）")
    if sample_count < args.codes:
        raise RuntimeError(f"Only {sample_count} training samples; need at least {args.codes}")

    emit(f"LOG|学習サンプル数：{sample_count} / {seen_samples}、パッチ次元数={dims}")
    x = torch.from_numpy(sample_pool[:sample_count].copy()).to(device=device, dtype=torch.float32).div_(255.0)
    x = torch.where(x <= 0.04045, x / 12.92, torch.pow((x + 0.055) / 1.055, 2.4))
    del sample_pool

    codebooks, scales = [], []
    residual = x.clone()
    for stage in range(args.stages):
        emit(f"LOG|残差ベクトル量子化を学習中：第{stage + 1}/{args.stages}段階")
        centers = kmeans(residual, args.codes, args.kmeans_iterations, device, stage + 1, stage, args.stages)
        stage_scales, shader_centers = save_codebook(centers, stage, output_dir, args.block_size)
        scales.append(stage_scales)
        _, quantized = assign_codes(residual, shader_centers)
        residual = residual - quantized
        codebooks.append(shader_centers.detach().clone())
        emit(f"PROGRESS|training|{stage + 1}|{args.stages}|コードブック学習完了：第{stage + 1}/{args.stages}段階")
        del centers
    training_mse = float(torch.mean(residual.pow(2)).item())
    training_psnr = 99.0 if training_mse <= 1e-12 else 10.0 * np.log10(1.0 / training_mse)
    del x, residual

    layout = build_atlas_layout(frame_count, grid_w, grid_h, groups, 16384)
    if layout["atlasCount"] > args.max_atlases:
        raise RuntimeError(f"This clip needs {layout['atlasCount']} index atlases; limit is {args.max_atlases}. Reduce FPS/resolution or block size.")
    emit(f"LOG|アトラス配置：{layout['atlasWidth']}×{layout['atlasHeight']}、1枚あたり{layout['atlasColumns']}×{layout['atlasRows']}フレーム、アトラス{layout['atlasCount']}枚、段階グループ{groups}個")

    atlas_maps = []
    for atlas_index in range(layout["atlasCount"]):
        atlas_path = output_dir / f"index_atlas_{atlas_index:02d}.bin"
        atlas_maps.append(np.memmap(atlas_path, dtype=np.uint8, mode="w+", shape=(layout["atlasHeight"], layout["atlasWidth"], 4)))

    psnr_values = []
    emit(f"PROGRESS|encoding|0|{frame_count}|動画フレームをVQ変換しています")
    encoded_frames = 0
    for frame_index, frame in iter_frames(args.ffmpeg, args.input, args.width, args.height, args.fps):
        frame_tensor = srgb_to_linear(frame, device)
        patches = patch_tensor(frame_tensor, args.block_size, grid_h, grid_w)
        residual = patches
        ids_by_stage = []
        for centers in codebooks:
            labels, quantized = assign_codes(residual, centers)
            ids_by_stage.append(labels.to(torch.uint8))
            residual = residual - quantized
        mse = float(torch.mean(residual.pow(2)).item())
        psnr = 99.0 if mse <= 1e-12 else float(10.0 * np.log10(1.0 / mse))
        psnr_values.append(psnr)

        local_frame = frame_index % layout["framesPerAtlas"]
        atlas_index = frame_index // layout["framesPerAtlas"]
        tile_x = (local_frame % layout["atlasColumns"]) * layout["tileWidth"]
        tile_y = (local_frame // layout["atlasColumns"]) * layout["tileHeight"]
        for group in range(groups):
            start = group * 4
            packed = torch.stack(ids_by_stage[start:start + 4], dim=1).contiguous().cpu().numpy().reshape(grid_h, grid_w, 4)
            px = tile_x + (group % 2) * grid_w
            py = tile_y + (group // 2) * grid_h
            atlas_maps[atlas_index][py:py + grid_h, px:px + grid_w, :] = packed

        encoded_frames += 1
        if encoded_frames % 10 == 0:
            emit(f"PROGRESS|encoding|{encoded_frames}|{frame_count}|フレーム変換中：{encoded_frames}/{frame_count}（PSNR {psnr:.2f} dB）")
        del frame_tensor, patches, residual, ids_by_stage
    if encoded_frames != frame_count:
        raise RuntimeError(f"Frame count changed between passes: sample={frame_count}, encode={encoded_frames}")
    emit(f"PROGRESS|encoding|{encoded_frames}|{frame_count}|フレーム変換完了")
    for atlas in atlas_maps:
        atlas.flush()
    del atlas_maps

    sorted_psnr = sorted(psnr_values)
    stats = {
        "min": float(sorted_psnr[0]),
        "p01": float(sorted_psnr[max(0, int(len(sorted_psnr) * 0.01) - 1)]),
        "median": float(sorted_psnr[len(sorted_psnr) // 2]),
        "mean": float(sum(psnr_values) / len(psnr_values)),
        "max": float(sorted_psnr[-1]),
        "under30dB": int(sum(v < 30.0 for v in psnr_values)),
        "under35dB": int(sum(v < 35.0 for v in psnr_values)),
    }
    scale_r = [s[0] for s in scales]
    scale_g = [s[1] for s in scales]
    scale_b = [s[2] for s in scales]
    metadata = {
        "codec": "VQVideo-RVQ-v0.3",
        "note": "Spatial RVQ only. No temporal prediction, motion compensation or audio.",
        "width": args.width, "height": args.height,
        "fps": float(output_fps), "sourceFps": float(args.source_fps),
        "frameCount": frame_count, "blockSize": args.block_size,
        "gridWidth": grid_w, "gridHeight": grid_h,
        **layout,
        "codewords": args.codes, "stages": args.stages,
        "samplesPerFrame": args.samples_per_frame,
        "trainingSamples": sample_count, "kmeansIterations": args.kmeans_iterations,
        "trainingPSNR": float(training_psnr), "frameQuality": stats,
        "scaleR": scale_r, "scaleG": scale_g, "scaleB": scale_b,
        "device": str(device),
    }
    (output_dir / "metadata.json").write_text(json.dumps(metadata, indent=2), encoding="utf-8")
    index_bytes = layout["atlasCount"] * layout["atlasWidth"] * layout["atlasHeight"] * 4
    codebook_bytes = sum((output_dir / f"codebook_stage_{s:02d}.bin").stat().st_size for s in range(args.stages))
    emit(f"LOG|フレームPSNR：最小={stats['min']:.2f}、下位1%={stats['p01']:.2f}、平均={stats['mean']:.2f}、中央値={stats['median']:.2f} dB、30 dB未満={stats['under30dB']}フレーム")
    emit(f"LOG|変換完了：{frame_count} フレーム、{output_fps:.9g} fps、インデックスデータ={index_bytes / (1024**2):.1f} MiB、コードブック={codebook_bytes / 1024:.1f} KiB")
    emit("DONE|エンコード完了")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        emit(f"ERROR|{type(exc).__name__}: {exc}")
        raise
