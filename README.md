# AskAnywhere (AskAnything)

[![Build and Release](https://github.com/cforiky630/ask-anything/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/cforiky630/ask-anything/actions/workflows/build-and-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/cforiky630/ask-anything)](https://github.com/cforiky630/ask-anything/releases/latest)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-blue)
![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4)

轻量、免安装的 Windows 桌面效率工具：按 **`F1`** 划取屏幕、自动识别窗口与内容区域，在零安装依赖的便携包内集成 **贴图置顶、截图批注、像素取色、离线 OCR（PaddleOCR PP-OCRv6）、本地/云端英译中、以及基于 DeepSeek 的图文/选段流式问答**。

---

## 核心特性

- **极速智能选区与贴图**
  - 按 **`F1`** 秒开透明遮罩，自动结合窗口 Z 序、UI Automation 控件与四分之一分辨率梯度连通域算法识别窗口/卡片/段落框（本地纯计算，**冷启动 ~5 ms、热路径 ~1 ms、零 OCR 模型内存**）。
  - 支持多显示器独立遮罩与缩放；按 **`F3`** 将当前选区或剪贴板中的图片、Markdown、HTML 片段、表格直接贴出为悬浮预览窗（Markdown 自动排版、代码自动识别为代码块）。
  - 内置 8× 放大镜取色器（**`C`** 复制颜色值、单按 **`Shift`** 在 `#RRGGBB` / `rgb(...)` / `hsl(...)` 间切换并记忆、`Alt` 显示/隐藏）。
  - 预览窗支持 **10%–600% 滚轮平滑缩放**（放大采用最近邻保锐利边缘、缩小采用面积重采样保留细笔画），以及原图分辨率高清复制/导出。
- **截图批注工具**
  - 工具栏内置矩形、椭圆、箭头、画笔、像素级马赛克（移动选区时马赛克保持锁定原屏幕像素）、撤销（**`Ctrl+Z`**）与调色盘记忆。
- **高精度本地文字识别（OCR）**
  - 默认基于 **PaddleOCR PP-OCRv6 Small**（`rapidocrlite.dll`）纯离线识别，保留中英混排自然空格、缩进与版面间距；在未覆盖场景按需回退至内置 **Tesseract 5.2（`eng+chi_sim`）**，空白图跳过回退，90 秒闲置自动卸载。
- **离线 + 云端双模英译中**
  - **`Ctrl+T`** 一键对截图原文贴片覆盖翻译，或在结果卡片内翻译选中文本；再按 **`Ctrl+T`** 无损切回原文，无需重复推理。
  - 默认使用内置量化 **Opus-MT (`en-zh`)** 本地离线模型；右键翻译按钮可为当前预览或卡片无缝切换 **阿里云机器翻译（通用版）**。
  - **术语保护 (`TermMasker`)**：自动保护文件名、代码标识符（`snake_case` / `camelCase`）、URL、快捷键、版本号、计量单位（`%` / `℃` / `ms`）与自定义词表 `terms.txt`。
- **AI 图文 & 选段流式问答**
  - **`Ctrl+Enter`** 呼出提问栏，基于 DeepSeek `deepseek-flash` 流式输出并实时渲染为带语法结构、代码块与表格的 Markdown 卡片。
  - 选区过大时自动按长边 `1600 px` 缩放与 PNG/JPEG 自适应压缩；提取文字卡脱离原预览后仍可独立提问、置顶与复制。
- **低内存、高响应架构**
  - **独立推理子进程（`--worker`）**：OCR 与本地翻译模型运行在按需启停的隐藏子进程中，通过用户独占权限的异步命名管道流式通信，**托盘主进程全周期 PeakWS < 60 MB，90 秒闲置后子进程完全退出释放全部原生堆，主进程回落至 `~27 MB` Private / `~40 MB` Working Set（仅 `1.4 MB` 托管堆）**。
  - **ONNX Runtime 共享有界 Arena + 动态批压缩**：解码结束后即时向操作系统归还临时 Arena 空间，且短句在解码循环中提前退出计算，**实测峰值降低 ~350 MB 的同时不牺牲处理速度**。

---

## 快速上手（免编译直接用）

Windows 10 / 11（64 位）系统自带 `.NET Framework 4.8`，无需额外安装运行时：

1. 前往 [Releases 最新版本](https://github.com/cforiky630/ask-anything/releases/latest) 下载便携包 `AskAnywhere-v*-win-x64.zip`。
2. 解压到任意文件夹（保持 `AskAnywhere.exe` 与同级 DLL、`paddleocr/`、`tessdata/`、`translator/` 目录在一起）。
3. 双击运行 **`AskAnywhere.exe`**，程序会驻留系统托盘。

> **安全与隐私提示**：DeepSeek API Key 与阿里云 AccessKey 均通过当前 Windows 账户 **DPAPI** 加密存储在 `%LOCALAPPDATA%\AskEverywhere\settings.json`，不会明文落盘，且可在重装/覆盖程序目录后保留配置。

---

## 常用快捷键速查

| 场景 | 快捷键 / 操作 | 说明 |
| --- | --- | --- |
| 全局 | **`F1`** | 启动截屏选区（可通过托盘退出释放热键） |
| 全局 / 选区 | **`F3`** | 贴出当前选区或剪贴板内容（图片 / 文本 / Markdown / HTML / 表格） |
| 选区阶段 | **`Shift` + 拖拽** / **`Ctrl+A`** / 方向键 | 正方形约束 / 全屏选择 / 微调（`Shift`+方向键 10 px） |
| 选区放大镜 | **`C`** / 单按 **`Shift`** / **`Alt`** | 复制中心像素颜色 / 切换颜色格式 / 开关放大镜 |
| 预览与卡片 | **`Ctrl+C`** / **`Ctrl+S`** / **`Ctrl+0`** | 复制（文本卡可选区复制）/ 保存 PNG / 还原 100% |
| 翻译与问答 | **`Ctrl+T`** / 右键翻译图标 / **`Ctrl+Enter`** | 本地翻译或还原 / 切换云翻译 / 提问（`Shift+Enter` 换行） |
| 撤销与关闭 | **`Ctrl+Z`** / **`Esc`** 或右键 | 撤销批注 / 关闭预览或退出当前步骤 |

> 以上为默认快捷键，其中 10 项主要功能快捷键（全局截图/贴图、全选、复制、保存、翻译、提问、取色、撤销标注、还原缩放）均支持在 **设置 → 快捷键** 中点击录制自定义、实时冲突检测及一键恢复默认，并自动保存到 `settings.json`。

---

## 高级设置与环境变量

- **自定义保护词表**：点击设置页 **打开设置文件夹**，在旁边的 `terms.txt` 每行填写一个保留词（不区分大小写，支持 `C++`、`.NET` 等符号）。
- **可选环境变量**：
  - `ASK_EVERYWHERE_IN_PROCESS=1`：禁用 `--worker` 子进程隔离，改回主进程内执行 OCR/翻译（便于调试）。
  - `ASK_EVERYWHERE_ORT_ARENA=0`：完全关闭 ONNX Runtime CPU Arena，进一步降低单次推理峰值内存（推理耗时约增加 60%）。
  - `ASK_EVERYWHERE_KEEP_TERMS=0`：关闭翻译术语保护替换。
  - `ASK_EVERYWHERE_ORT_SPINNING=0` / `ASK_EVERYWHERE_ORT_MEMPATTERN=1`：调整 ONNX Runtime 线程池自旋与内存规划策略。

---

## 从源码构建与测试

Git 仓库仅托管源码与轻量资源，庞大的离线模型和原生运行时由 Release 托管并通过脚本一键拉取。

### 环境要求
- Windows 10/11 x64（自带 .NET Framework 4.8 与 `csc.exe`）
- PowerShell 5.1+
- *（可选）* x64 `MinGW-w64 g++`（仅在修改 `src/native/opustranslate.cpp` 后需要重编）

### 构建步骤

```powershell
# 1. 下载并校验离线 OCR/翻译模型及原生运行时到 vendor/
powershell -ExecutionPolicy Bypass -File .\tools\fetch-vendor.ps1

# 2. （可选）重新编译 C++ ONNX Runtime 桥接 DLL
powershell -ExecutionPolicy Bypass -File .\native\build-native.ps1

# 3. 编译主程序与同步运行环境到 dev\AskAnywhere.exe
powershell -ExecutionPolicy Bypass -File .\build.ps1

# 4. （可选）生成可分发的便携压缩包到 dist\
powershell -ExecutionPolicy Bypass -File .\tools\package-release.ps1 -Version v1.0.0
```

### 运行测试

```powershell
# 在不可见隔离 Windows 桌面中运行全部 22 项默认冒烟测试（不干扰当前桌面与真实配置）
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run.ps1
```

更多测试说明请参考 [tests/README.md](tests/README.md)。

---

## GitHub Actions 自动构建与发布

仓库内置 [build-and-release.yml](.github/workflows/build-and-release.yml)：
- **每次向 `main` 提交或发起 PR**：自动拉取/缓存 `vendor` 依赖、编译 `opustranslate.dll` 与 `AskAnywhere.exe`、运行无头冒烟测试套件，并上传 `AskAnywhere-ci-<sha>-win-x64.zip` 构建产物（附 `SHA256SUMS.txt`）。
- **推送 `v*` 标签（如 `git tag v1.0.1 && git push origin v1.0.1`）或在 Actions 手动触发并填入 `release_tag`**：自动打包并发布到 GitHub Releases。

---

## 目录结构

```text
├── .github/workflows/   # CI 自动编译、测试与 Release 发布工作流
├── assets/              # 应用图标与托盘图标资源
├── docs/                # 历史版本审查日志与维护记录
├── native/              # ONNX Runtime C API 头文件与 MinGW 编译脚本
├── src/                 # C# WinForms 源码与 C++ 推理桥接 (src/native/)
├── tests/               # 22 项默认隔离桌面测试 + 交互/诊断工具
├── tools/               # vendor 模型拉取脚本、Release 打包脚本与图标生成工具
├── vendor/              # 第三方开源许可协议与本地模型存放目录（运行时按需拉取）
└── build.ps1            # 零外部 SDK 依赖的单脚本编译入口
```

---

## 开源协议与致谢

- [RapidOCRLite](https://github.com/RapidAI/RapidOCRLite) & [PaddleOCR PP-OCRv6](https://rapidai.github.io/RapidOCRDocs/main/en/model_licenses/) (Apache-2.0) — 查看 `vendor/paddleocr/` 下的许可文件
- [Tesseract 5.2](https://github.com/charlesw/tesseract) & [tessdata_fast](https://github.com/tesseract-ocr/tessdata_fast) (Apache-2.0)
- [ONNX Runtime](https://github.com/microsoft/onnxruntime) (MIT) & Opus-MT `en-zh`
