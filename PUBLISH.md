# 发布到 GitHub

这份说明写给接手发布的同事。发布包已经整理好：把收到的 `H3Panel-v1.0.0.zip` 解压，会得到 `H3Panel\` 目录（里面就是仓库的全部内容）。下文以这个目录为工作目录。

---

## 0. 发布前检查

在 Windows 上进入解压后的 `H3Panel` 目录，确认：

```text
H3Panel\H3Panel.exe       ← 88 KB，能双击打开
H3Panel.cs               ← 源码
api_server.py            ← 网关
start_h3.ps1             ← 启动脚本
install_h3.ps1           ← 安装脚本
fix_firewall.ps1         ← 防火墙脚本
download_h3_image_comfyorg.ps1
requirements-api.txt
workflows/               ← 两个 H3 工作流
docs/                    ← 五份中文文档
README.md
LICENSE
.gitignore
h3_network.example.json
```

> **不要提交** `ComfyUI_windows_portable/`、`models/`、`logs/`、`.venv-api/`、`lora_state.json`、`h3_network.json`（已在 `.gitignore` 中排除）。发布包本身不含模型，仓库应该保持几 MB 以内。

---

## 1. 创建 GitHub 仓库

### 方式 A：网页

1. 打开 <https://github.com/new>；
2. Repository name：`H3Panel`；
3. Description：`MiniMax-H3-Image 本地部署控制面板：ComfyUI 启停、状态监控、LoRA 管理与 OpenAI 兼容网关`；
4. 选择 Public 或 Private；
5. **不要**勾选 Add README / .gitignore / license（本地已有）；
6. Create repository。

### 方式 B：GitHub CLI

```bash
gh repo create H3Panel --public --source=. --remote=origin --push
```

（需要先 `gh auth login`。）

---

## 2. 初始化并推送

在解压后的 `H3Panel` 目录打开 Git Bash / PowerShell：

```bash
cd "D:\你的路径\H3Panel"   # 换成实际解压路径（PowerShell 或 Git Bash 均可）
git init
git add .
git commit -m "H3Panel v1.0.0: MiniMax-H3-Image control panel + OpenAI-compatible gateway"
git branch -M main
git remote add origin https://github.com/<你的用户名>/H3Panel.git
git push -u origin main
```

如果仓库是网页新建的且带默认 README，先：

```bash
git pull --rebase origin main
git push -u origin main
```

### 建议的仓库设置

- **About**：填上面的 Description；
- **Topics**：`comfyui`、`minimax`、`h3`、`text-to-image`、`openai-api`、`windows`、`winforms`；
- **Releases**：按第 3 步发布；
- **Issues**：开启；
- **Discussions**：可选。

---

## 3. 打 Release

### 3.1 生成 zip

在 `H3Panel` 目录的上一级（不是 `H3Panel` 里面）：

```powershell
Compress-Archive -Path .\H3Panel -DestinationPath .\H3Panel-v1.0.0.zip -Force
Get-FileHash .\H3Panel-v1.0.0.zip -Algorithm SHA256
```

把 SHA256 记下来，写进 Release 说明，方便别人校验。

### 3.2 创建 tag 和 Release

```bash
git tag -a v1.0.0 -m "H3Panel v1.0.0"
git push origin v1.0.0
```

网页：仓库 → Releases → Draft a new release：

- Tag：`v1.0.0`
- Title：`H3Panel v1.0.0`
- 上传 `H3Panel-v1.0.0.zip`
- 说明可复制下面的模板。

### 3.3 Release 说明模板

```markdown
## H3Panel v1.0.0

MiniMax-H3-Image 本地部署控制面板，附 OpenAI 兼容网关。

### 包含
- H3Panel.exe（免安装 WinForms 面板）
- api_server.py（OpenAI 兼容 API 网关）
- start_h3.ps1 / install_h3.ps1 / fix_firewall.ps1
- 文生图、图像编辑两个 API 工作流
- 中文文档：使用、配置、ComfyUI 连接、网关部署、常见问题

### 不包含
- 模型权重（约 49.3 GB，请按 docs/ComfyUI连接.md 下载）
- ComfyUI 本体（请自行下载便携版）

### 校验
SHA256: <粘贴 zip 的 SHA256>

### 快速开始
1. 解压，把 ComfyUI_windows_portable 放到根目录
2. 下载模型到 models/
3. 运行 install_h3.ps1
4. 双击 H3Panel\H3Panel.exe，点「启动」
```

---

## 4. README 展示检查

- 仓库首页应能直接看到 `H3Panel/shots/current.png` 截图。README 里的相对路径是 `H3Panel/shots/current.png`，与仓库结构一致；
- 文档内链接是相对路径；GitHub 会把中文文件名 URL 编码，能正常打开；
- 若图片不显示，检查 `shots` 目录是否被 `.gitignore` 误伤（不会，已只忽略根目录运行时文件）。

---

## 5. 发布前最后一轮自测

在一台**没有开发环境**的 Windows 上：

1. 解压 zip 到 `D:\H3Panel`；
2. 放入 `ComfyUI_windows_portable` 和 `models`；
3. 右键 `install_h3.ps1` → PowerShell 运行；
4. 双击 `H3Panel\H3Panel.exe` → 启动；
5. 浏览器打开 <http://127.0.0.1:8188> 和 <http://127.0.0.1:8000/docs>；
6. 用 `docs/网关部署.md` 里的 curl 出一张图；
7. 面板点「卸载显存」，确认显存下降；
8. 关掉面板，确认服务仍在跑；
9. 重启电脑，用 `H3Panel\H3Panel.exe --start` 验证命令行启动。

---

## 6. 版本与后续更新

- 版本号写在 `H3Panel.cs` 底部状态栏（`H3Panel 1.0`）和 README 标题里；发新版时同步改；
- 建议维护 `CHANGELOG.md`（已附模板）；
- 更新流程：改代码 → `build-panel.cmd` 重新编译 → 本地自测 → 更新 `CHANGELOG.md` → `git commit` → `git tag v1.0.1` → 上传新 zip。

---

## 7. 许可证与合规

- 仓库根目录已放 MIT `LICENSE`（版权人写的是 `H3Panel contributors`，发布前可改成你的名字/ID）；
- 模型权重版权归 MiniMax / Comfy-Org，仓库不要上传权重；
- 如果使用了第三方代码/字体/图标，确认许可证兼容并在 README 致谢；
- `H3Panel.ico` 为项目自带图标，如来自网络请确认授权。

---

## 8. 常见发布问题

| 问题 | 处理 |
| --- | --- |
| `git push` 被拒（non-fast-forward） | `git pull --rebase origin main` 后再 push |
| zip 太大（>100 MB） | 检查是否误提交了 models/ComfyUI；执行 `git status` 清理 |
| 图片在 GitHub 不显示 | 确认路径大小写与仓库一致（Windows 不区分，GitHub 区分） |
| exe 被 GitHub 标记病毒 | 正常，未签名 exe 常被误报；在 Release 说明里放 SHA256，建议用户自行编译 |
| 中文文件名 404 | GitHub 支持 UTF-8 文件名，复制链接时让浏览器自动编码 |
| 想加 Actions 自动构建 | 可选：Windows runner 上跑 `build-panel.cmd`，产物作为 artifact；本项目不依赖 CI |

---

## 9. 需要交付给发布同事的文件

把整个 `dist\H3Panel` 目录（或 `H3Panel-v1.0.0.zip`）发过去即可，不需要开发机上的其它东西。发布同事只需要：

- 一个 GitHub 账号；
- Git（或 GitHub Desktop）；
- 能打开 zip。

发布完成后，把仓库地址和 Release 链接回传即可。
