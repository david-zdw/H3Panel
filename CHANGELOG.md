# 更新日志

## v1.0.0 — 2026-12-01

首个发布版本。

### 新增
- H3Panel 桌面控制面板（Windows WinForms，免安装单 exe）
  - 一键启动 / 停止 / 重启 ComfyUI + H3 API
  - ComfyUI 版本、队列、API 延迟、GPU 利用率/温度/功耗、显存状态展示
  - LoRA 目录扫描、持久启用、强度调节（0–2）
  - 30 分钟空闲自动卸载显存，支持手动卸载
  - 四路日志查看（ComfyUI/API 的 stdout/stderr）
  - 最近出图缩略图
  - 命令行：`--start`、`--stop`、`--restart`、`--status`、`--unload`、`--lora`、`--off`、`--open`
- OpenAI 兼容网关 `api_server.py`
  - `POST /v1/images/generations`（文生图）
  - `POST /v1/images/edits`（图像编辑，multipart/JSON，最多 16 张参考图）
  - `GET /v1/models`、`GET /health`
  - `POST /v1/debug/validate-workflow`、`GET/POST /v1/debug/lora`、`POST /v1/debug/unload`
  - Bearer API Key 鉴权（可选）
- 一键安装脚本 `install_h3.ps1`、启动脚本 `start_h3.ps1`、防火墙脚本 `fix_firewall.ps1`、模型下载脚本 `download_h3_image_comfyorg.ps1`
- 中文文档：使用说明、配置说明、ComfyUI 连接、网关部署、常见问题、发布说明

### 说明
- 模型权重不随包提供（约 49.3 GB）
- 仅随带 MiniMax-H3-Image 的 t2i / edit 两个 API 工作流
- 支持 Windows 10/11 x64、.NET Framework 4.8、NVIDIA 驱动 ≥ 580
