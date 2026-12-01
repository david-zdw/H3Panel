# 让 H3Panel 连接 ComfyUI

H3Panel 没有自己的推理引擎，所有出图都交给 ComfyUI。所以「连接 ComfyUI」实际上是把三件事配好：

1. **ComfyUI 程序**能被 `start_h3.ps1` 找到并启动；
2. **模型文件**放在 ComfyUI 能读到的目录；
3. **H3 节点**在 ComfyUI 0.45+ 中存在（MiniMax-H3 已内置，不需要装自定义节点）。

有三种常见场景，按你的情况选一种。

---

## 场景 A：使用随包的 ComfyUI 便携版（推荐）

### A1. 放置目录

下载 [ComfyUI Windows 便携版](https://github.com/comfyanonymous/ComfyUI/releases)（`ComfyUI_windows_portable`），解压后放到发布包根目录，和 `start_h3.ps1` 同级：

```text
H3Panel/
├─ H3Panel/
│  └─ H3Panel.exe
├─ start_h3.ps1
├─ api_server.py
└─ ComfyUI_windows_portable/
   ├─ ComfyUI/
   │  └─ main.py
   ├─ python_embeded/
   │  └─ python.exe
   └─ update/
```

只要 `ComfyUI\main.py` 和 `python_embeded\python.exe` 存在即可。目录名必须保持 `ComfyUI_windows_portable`，否则用 `-Portable` 指定。

### A2. 下载模型

在发布包根目录执行（**用绝对路径**，把 `E:\H3Panel` 换成你的实际目录）：

```powershell
powershell -ExecutionPolicy Bypass -File .\download_h3_image_comfyorg.ps1 -DestRoot "E:\H3Panel\models"
```

脚本会：

- 优先走 ModelScope（国内快），失败自动切 `hf-mirror.com`；
- 逐个文件校验大小与 SHA256；
- 支持断点续传，重复运行只补缺失文件；
- 先 `-DryRun` 可只看计划不下载。

下载完成后目录应为：

```text
models/
├─ diffusion_models/
│  └─ minimax_h3_image_pruned_int8_convrot.safetensors   20.98 GB
├─ text_encoders/
│  └─ qwen3vl_32b_minimax_h3_int8_convrot.safetensors    27.14 GB
└─ vae/
   └─ minimax_h3_image_vae_fp16.safetensors               1.17 GB
```

### A3. 一键安装

```powershell
powershell -ExecutionPolicy Bypass -File .\install_h3.ps1
```

它会：

1. 检查 ComfyUI、模型、驱动、磁盘；
2. 写 `ComfyUI\extra_model_paths.yaml`，把 `models/` 挂进 ComfyUI；
3. 用 `python_embeded` 安装网关依赖（fastapi、uvicorn、httpx、python-multipart）；
4. 创建桌面快捷方式（优先指向 `H3Panel\H3Panel.exe`）。

可选参数：`-Start` 安装完直接启动，`-DryRun` 只检查不修改，`-SkipDeps` 跳过 pip，`-SkipShortcut` 不建快捷方式。

### A4. 启动验证

1. 双击 `H3Panel\H3Panel.exe` → 点「启动」；
2. 状态徽章变绿「运行中 · ComfyUI + API」；
3. 浏览器打开 <http://127.0.0.1:8188>，能看到 ComfyUI 界面即成功。

---

## 场景 B：连接已有的 ComfyUI（不移动原安装）

### B1. 让脚本找到它

`start_h3.ps1` 的查找顺序：

1. `-Portable` 参数；
2. 发布包根目录下的 `ComfyUI_windows_portable`；
3. 发布包上级目录下的 `ComfyUI_windows_portable`；
4. `F:\ComfyUI\ComfyUI_windows_portable`。

因此最省事的是用参数：

```powershell
powershell -ExecutionPolicy Bypass -File .\start_h3.ps1 -Portable "D:\ComfyUI\ComfyUI_windows_portable"
```

面板启动时也要知道路径：

```text
H3Panel\H3Panel.exe --portable "D:\ComfyUI\ComfyUI_windows_portable"
```

### B2. 让 ComfyUI 找到模型

如果模型已经在 ComfyUI 的 `models` 目录里，跳过这一步。否则编辑（或让 `install_h3.ps1` 生成）`ComfyUI\extra_model_paths.yaml`：

```yaml
h3_models:
    base_path: E:/H3Panel/models
    diffusion_models: diffusion_models
    text_encoders: text_encoders
    vae: vae
    loras: loras
```

`base_path` 指向包含 `diffusion_models`、`text_encoders`、`vae` 的父目录；路径用正斜杠。改完重启 ComfyUI。

### B3. 确认版本与节点

- ComfyUI **0.45.0 或更新**（MiniMax-H3 节点从该版本起内置）；
- 打开 <http://127.0.0.1:8188>，在节点搜索里能看到 `MiniMaxH3ImageConditioning`；
- 或用 API 验证：

```powershell
Invoke-RestMethod http://127.0.0.1:8188/object_info/MiniMaxH3ImageConditioning
```

返回 JSON（而不是 404）即节点存在。找不到就升级 ComfyUI（便携版运行 `update\update_comfyui.bat`）。

### B4. 启动验证

```powershell
powershell -ExecutionPolicy Bypass -File .\start_h3.ps1 -Status
```

应看到 `[H3] ComfyUI: running` 与 `[H3] H3 API: running`。然后再启动面板。

---

## 场景 C：ComfyUI 在另一台机器上

面板的「启动/停止」只会操作本机的 `start_h3.ps1`，**不能远程启停**。远程场景推荐这样部署：

1. 在**跑 ComfyUI 的机器**上启动 ComfyUI，监听 `0.0.0.0:8188`；
2. 在**跑网关的机器**上（可以和 ComfyUI 同一台）设置：
   ```powershell
   $env:COMFY_URL = "http://192.168.1.50:8188"
   $env:PUBLIC_COMFY_URL = "http://192.168.1.50:8188"
   cd E:\H3Panel
   .\python_embeded\python.exe api_server.py --host 0.0.0.0 --port 8000
   ```
   或者在本机 `start_h3.ps1` 能启动一个本地 ComfyUI 的前提下，只把 `COMFY_URL` 指向远程（不推荐，容易混淆）。
3. 面板用 `--comfy http://192.168.1.50:8188 --api http://127.0.0.1:8000` 查看状态；
4. 远程 ComfyUI 机器要放行 8188/TCP。

> 网关到 ComfyUI 是 HTTP 轮询，延迟主要取决于网络；同机部署最稳。

---

## 模型清单（H3-Image 必需）

| 文件 | 目录 | 大小 | SHA256（前 16 位） |
| --- | --- | --- | --- |
| `minimax_h3_image_pruned_int8_convrot.safetensors` | `models/diffusion_models/` | 20,979,314,802 B（20.98 GB） | `83eb140f1ff95c06` |
| `qwen3vl_32b_minimax_h3_int8_convrot.safetensors` | `models/text_encoders/` | 27,141,342,152 B（27.14 GB） | `bc2ced0fbea64757` |
| `minimax_h3_image_vae_fp16.safetensors` | `models/vae/` | 1,168,505,312 B（1.17 GB） | `d80e9c2e5cfc9844` |

工作流中的加载器节点必须与文件名完全一致：

| 节点 | 参数 |
| --- | --- |
| `UNETLoader` | `unet_name = minimax_h3_image_pruned_int8_convrot.safetensors`，`weight_dtype = default` |
| `CLIPLoader` | `clip_name = qwen3vl_32b_minimax_h3_int8_convrot.safetensors`，`type = minimax` |
| `VAELoader` | `vae_name = minimax_h3_image_vae_fp16.safetensors` |

重命名文件可以，但必须同步改工作流里的名字（或在 ComfyUI 里重新选一次）。

### 可选模型

| 用途 | 文件 | 说明 |
| --- | --- | --- |
| Prompt Enhancer | `qwen3.5_9b_w4a8_gptq.safetensors` | `download_h3_image_comfyorg.ps1 -WithPromptEnhancer`；非必需 |
| BF16 DiT | `minimax_h3_image_pruned_bf16.safetensors` | 40.2 GB，需 32GB+ 显存，3090 不建议 |
| LoRA | `kook-h3-image-chenxing.safetensors` | 放到 `models/minimax_h3_image/loras/`，面板自动扫描 |

---

## H3Panel 是怎么跟 ComfyUI 通信的

面板只读状态，不干预推理：

| 面板功能 | ComfyUI 接口 |
| --- | --- |
| ComfyUI 卡片「运行中」+ 版本 | `GET /system_stats` |
| 队列 running/pending | `GET /queue` |
| 卸载显存 | `POST /free`（或网关 `/v1/debug/unload`） |
| 最近出图 | 读取 `ComfyUI/output` 目录 |
| 启动/停止 | 调用 `start_h3.ps1`，不是 HTTP |

网关（`api_server.py`）则通过以下接口提交任务：

| 用途 | 接口 |
| --- | --- |
| 提交工作流 | `POST /prompt` |
| 查询结果 | `GET /history/{prompt_id}` |
| 取图 | `GET /view?filename=...` |
| 健康检查 | `GET /system_stats` |
| 卸载 | `POST /free` |

因此**不需要安装任何 H3Panel 专用 ComfyUI 插件**，只要 ComfyUI 正常、模型齐全即可。

---

## 自检清单

按顺序执行，全部通过就说明连接没问题：

```powershell
# 1. ComfyUI 活着
Invoke-RestMethod http://127.0.0.1:8188/system_stats | ConvertTo-Json -Depth 4

# 2. H3 节点存在
Invoke-RestMethod http://127.0.0.1:8188/object_info/MiniMaxH3ImageConditioning | Out-Null; "node ok"

# 3. 网关活着
Invoke-RestMethod http://127.0.0.1:8000/health | ConvertTo-Json -Depth 4

# 4. 网关的两个后端都加载了
(Invoke-RestMethod http://127.0.0.1:8000/health).backends
```

`/health` 关键字段：

```json
{
  "ok": true,
  "comfyui": "http://127.0.0.1:8188",
  "backends": { "t2i": true, "edit": true },
  "default_model": "minimax-h3-image",
  "idle": { "enabled": true, "loaded": true, "seconds": 123, "after": 1800 }
}
```

`t2i` / `edit` 任一为 `false`，说明对应的 `workflows/*.json` 没加载成功，看 `logs/api.out.log` 里的启动日志。

---

## 常见连接错误

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| `ComfyUI_windows_portable not found` | 目录位置不对或名字被改 | 放到发布包根目录，或 `-Portable` 指定 |
| `port 8188 already in use` | 已有 ComfyUI 在跑 | 先停旧的，或直接复用（面板会显示运行中） |
| ComfyUI 页面能开，但面板显示「已停止」 | 面板连的地址不对 | 检查 `--comfy`，默认 `http://127.0.0.1:8188` |
| 生成报 `Value not in list: unet_name ...` | 模型文件名不匹配 | 对照第 3 节改名，或改工作流 |
| 生成报 `CLIPLoader ... type` | ComfyUI 太旧不认识 `minimax` | 升级到 0.45+ |
| 生成报 `out of memory` | 显存不足 | 关闭其它占显存程序；`--reserve-vram 1.0` 已默认开启 |
| `MiniMaxH3ImageConditioning` 404 | 节点不存在 | 升级 ComfyUI |
| 出图很慢（>1 分钟） | 首次加载模型 / 机械盘 | 首张属正常；后续热跑约 9 秒（3090 2048²） |

更多见 [常见问题](常见问题.md)。
