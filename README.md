# H3Panel · MiniMax-H3-Image 本地部署控制面板

> 一个原生 Windows 桌面面板：管理 ComfyUI 与 MiniMax-H3-Image 推理服务，并把本机 GPU 变成 OpenAI 兼容的生图网关。

![H3Panel 主界面](H3Panel/shots/current.png)

H3Panel 不包含模型权重。面板本身不会修改你的 ComfyUI 安装；只有 `install_h3.ps1` 会写一个 `extra_model_paths.yaml` 把模型目录挂进去。装好之后，双击 `H3Panel\H3Panel.exe`，点「启动」，就可以在浏览器里用 ComfyUI，或通过 `http://127.0.0.1:8000` 调用 OpenAI 兼容 API 出图。

---

## 功能特性

- **一键启停**：启动 / 停止 / 重启 ComfyUI + H3 API，后台隐藏运行，不弹浏览器窗口
- **状态总览**：ComfyUI 版本与队列、API 健康与延迟、GPU 利用率 / 温度 / 功耗、显存与内存
- **LoRA 管理**：自动扫描 `models` 下的 LoRA，点一行即可持久启用，强度 0–2（步进 0.05），重启后仍生效
- **显存控制**：30 分钟无任务自动卸载模型；也可手动「卸载显存」，下次生成自动加载
- **日志查看**：ComfyUI / API 的 stdout、stderr 四个视图，实时刷新，一键打开日志目录
- **最近出图**：自动显示输出目录最新 4 张图，单击打开
- **命令行**：`--start`、`--stop`、`--restart`、`--status`、`--unload`、`--lora`、`--off`、`--open`，可写进脚本或快捷方式
- **OpenAI 兼容网关**：`/v1/images/generations`、`/v1/images/edits`、`/v1/models`、`/health`，支持最多 16 张参考图
- **免安装**：原生 C# WinForms，单 exe，依赖 Windows 自带的 .NET Framework 4.8，无需额外运行时

---

## 目录结构

```text
H3Panel/                        ← 发布包根目录（本目录）
├─ H3Panel/
│  ├─ H3Panel.exe               ← 双击即用（主程序）
│  ├─ H3Panel.cs                ← 面板源码（可自行编译）
│  ├─ H3Panel.ico               ← 图标
│  ├─ H3Panel.manifest          ← DPI 清单
│  ├─ build-panel.cmd           ← 一键重新编译 exe
│  └─ shots/                    ← 截图
├─ api_server.py                ← OpenAI 兼容 API 网关（H3 API :8000）
├─ start_h3.ps1                 ← 启动/停止 ComfyUI + API 的底层脚本
├─ install_h3.ps1               ← 新机器一键安装脚本
├─ fix_firewall.ps1             ← 开放 8188/8000 防火墙规则（局域网/远程访问）
├─ download_h3_image_comfyorg.ps1 ← 模型权重下载脚本（约 49.3 GB）
├─ requirements-api.txt         ← 网关 Python 依赖
├─ docs/                        ← 使用说明、配置、ComfyUI 连接、网关部署、FAQ
└─ workflows/
   ├─ minimax_h3_t2i_api.json        ← 文生图 API 工作流
   └─ minimax_h3_image_edit_api.json ← 图像编辑 API 工作流
```

ComfyUI 便携版放在本目录下（与 `start_h3.ps1` 同级）：

```text
H3Panel/
├─ ComfyUI_windows_portable/
│  ├─ ComfyUI/
│  └─ python_embeded/
├─ models/                      ← 模型权重（约 49.3 GB）
│  ├─ diffusion_models/
│  ├─ text_encoders/
│  ├─ vae/
│  └─ loras/
├─ logs/                        ← 运行日志（自动创建）
└─ H3Panel\H3Panel.exe ...
```

已有自己的 ComfyUI 安装时，不必移动它：`H3Panel\H3Panel.exe --portable "D:\ComfyUI\ComfyUI_windows_portable"`，或把快捷方式的目标改成带参数的形式即可。

---

## 系统要求

| 项目 | 要求 |
| --- | --- |
| 操作系统 | Windows 10 / 11 x64 |
| 显卡 | NVIDIA GPU，建议 24 GB 显存起（RTX 3090 实测） |
| 驱动 | NVIDIA 驱动 ≥ 580 |
| ComfyUI | 0.45.0 或更新（MiniMax-H3 节点为内置核心节点） |
| 磁盘 | 模型约 49.3 GB，另需 10 GB 以上余量 |
| 运行库 | .NET Framework 4.8（Windows 10/11 自带） |
| Python | 仅网关需要；`install_h3.ps1` 会用便携版自带的 `python_embeded` 自动安装依赖 |

> 模型权重未随包提供。国内推荐 ModelScope，可用 `download_h3_image_comfyorg.ps1` 自动下载并校验 SHA256。

---

## 快速开始

1. **放置 ComfyUI**：把 `ComfyUI_windows_portable` 放到本目录下；已有安装则跳过，稍后用 `--portable` 指过去。
2. **下载模型**（约 49.3 GB）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\download_h3_image_comfyorg.ps1 -DestRoot .\models
   ```
   或手动放到 `models\diffusion_models`、`models\text_encoders`、`models\vae`（文件名见 [ComfyUI 连接](docs/ComfyUI连接.md)）。
3. **一键安装**（安装 Python 依赖、写 `extra_model_paths.yaml`、建桌面快捷方式）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install_h3.ps1
   ```
4. **启动面板**：双击 `H3Panel\H3Panel.exe`，点「启动」。首次启动加载模型较慢，属正常。
5. **开始使用**：
   - ComfyUI 网页端：<http://127.0.0.1:8188>
   - API 文档（Swagger）：<http://127.0.0.1:8000/docs>
   - 健康检查：<http://127.0.0.1:8000/health>

> `workflows/` 里的两个 JSON 是 **API 格式**工作流，供网关调用，不能直接拖进 ComfyUI 网页端。要在网页端出图，请自己搭 H3 节点工作流，或用网关的 `/v1/images/generations` 接口。

---

## 使用方式

### 方式一：用 ComfyUI 图形界面

启动后打开 <http://127.0.0.1:8188>，在 ComfyUI 里自己搭一套 H3 节点工作流即可出图。面板负责启停和监控，不干扰 ComfyUI 的正常使用。

> 随包的 `workflows/*.json` 是 API 格式，供网关调用，不是 ComfyUI 网页端的工作流文件。

### 方式二：当 OpenAI 兼容网关用（程序调用）

启动后把 `http://127.0.0.1:8000/v1` 当作 OpenAI 的 `base_url`，`api_key` 随便填（默认未启用鉴权）：

```bash
curl -s http://127.0.0.1:8000/v1/images/generations \
  -H "Content-Type: application/json" \
  -d '{"prompt":"a red apple on a wooden table, studio light","size":"2048x2048","seed":42}'
```

```python
from openai import OpenAI

client = OpenAI(base_url="http://127.0.0.1:8000/v1", api_key="not-needed")
r = client.images.generate(
    model="minimax-h3-image",
    prompt="a red apple on a wooden table, studio light",
    size="2048x2048",
    extra_body={"seed": 42},
)
print(r.data[0].b64_json[:80])
```

编辑图片用 `/v1/images/edits`（multipart 上传，最多 16 张参考图）。详见 [网关部署](docs/网关部署.md)。

### 方式三：接入 DSH 生图工作台（推荐）

[DSH 生图工作台](https://github.com/david-zdw/dsh-image-studio)（`dsh-image-studio`）是 DeepSeek Harness 的侧边栏生图插件，自带 **OpenAI 兼容** 服务商入口。把 H3Panel 的网关填进去，本机 3090 的 H3 就能和 Agnes / GPT Image / Grok 等云端服务商在同一个面板里并列切换——提示词库、参考图、最近生成历史都能直接复用，不用在两个工具之间来回倒图。

配置步骤（工作台 → 右上角「配置」→ 服务商选「OpenAI 兼容」）：

| 配置项 | 填写值 |
| --- | --- |
| Base URL | `http://127.0.0.1:8000` |
| 接口路径 | `/v1/images/generations` |
| 模型 | `minimax-h3-image` |
| API Key | 默认未鉴权，随便填；若 `h3_network.json` 设置了 `api_key`，填同一个值 |

保存后点「嗅探模型」，勾选 `minimax-h3-image` 并保存，主面板就会出现 H3 档位。图生图会自动改用 `/v1/images/edits`，最多 16 张参考图。

使用建议：

- 工作台出图档位选 **2K / 4K**。H3 的有效面积下限是 4 MP，`1K` 会被自动抬到约 2048×2048，不如直接选 2K。
- 图生图时第一张参考图是被编辑的原图，提示词里用 `<Picture 1>`、`<Picture 2>` 指代。
- 分工：H3Panel 管 ComfyUI 启停、GPU/显存和 LoRA；生图工作台管提示词、参数、多服务商切换与历史。云端 API 与本机 H3 共用一个下拉，按需切换即可。

---

## 文档导航

| 文档 | 内容 |
| --- | --- |
| [使用说明](docs/使用说明.md) | 面板每个按钮、状态卡片、LoRA、日志、CLI 的详细用法 |
| [配置说明](docs/配置说明.md) | `h3_network.json`、端口、环境变量、LoRA 状态、路径发现规则 |
| [ComfyUI 连接](docs/ComfyUI连接.md) | 便携版/已有安装两种接法、模型清单、自检与排错 |
| [网关部署](docs/网关部署.md) | OpenAI 兼容 API 的完整接口、参数、鉴权、反向代理与远程访问 |
| [常见问题](docs/常见问题.md) | 启动失败、端口占用、模型找不到、显存不足等 |
| [发布到 GitHub](PUBLISH.md) | 给接手发布的同事：仓库初始化、Release、README 展示 |

---

## 命令行速查

```text
H3Panel\H3Panel.exe                        打开面板
H3Panel\H3Panel.exe --start                后台启动 ComfyUI + API（不弹浏览器）
H3Panel\H3Panel.exe --stop                 停止两个服务
H3Panel\H3Panel.exe --restart              重启
H3Panel\H3Panel.exe --status               打印状态
H3Panel\H3Panel.exe --unload               卸载显存里的模型（下次生成自动加载）
H3Panel\H3Panel.exe --open                 打开 ComfyUI 网页端
H3Panel\H3Panel.exe --lora <file> [--strength 0.9]   启用持久 LoRA
H3Panel\H3Panel.exe --off                  关闭持久 LoRA
--dir <base>  --portable <dir>  --comfy <url>  --api <url>
```

示例：开机自启可创建计划任务执行 `H3Panel\H3Panel.exe --start`；`--start` 会等待两个服务就绪，成功返回 0，超时返回 1，适合脚本判断。

---

## 说明与许可

- 面板与脚本为个人开发工具，按现状提供，使用风险自负。
- MiniMax-H3-Image 模型权重版权归 MiniMax / Comfy-Org 所有，请遵循其模型许可证。
- 本仓库代码建议以 MIT 许可发布（发布前请确认 `LICENSE` 中的署名）。
