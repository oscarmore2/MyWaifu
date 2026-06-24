# MyWaifu

一个基于 Unity 的 AI 虚拟伴侣项目，集成了 VRM 3D 角色、多模态对话（语音 + 文本）、本地/云端语音合成与识别，以及主流大语言模型支持。

## 技术栈

| 模块 | 技术 |
|------|------|
| 核心框架 | [ChatdollKit](https://github.com/uezo/ChatdollKit) v0.8.16 |
| 3D 角色 | [VRM](https://github.com/vrm-c/UniVRM) + [UniGLTF](https://github.com/LabMagic/UniGLTF) |
| 唇形同步 | uLipSync |
| 本地语音 | [SherpaONNX](https://github.com/EitanWong/com.eitan.sherpa-onnx-unity)（离线 STT/TTS）|
| 云端 STT | [Whisper.unity](https://github.com/Macoron/whisper.unity) / OpenAI / Azure |
| LLM | Claude (Anthropic) / ChatGPT (OpenAI) / Gemini (Google) |
| 语音合成 | Voicevox / StyleBertVITS2 / NijiVoice / AivisCloud / Azure / OpenAI TTS / SherpaONNX |
| AI 辅助开发 | [Unity MCP](https://github.com/ivanmurzak/Unity-MCP)（`com.ivanmurzak.unity.mcp`）|
| 动画 | Anime Girl Idle Animations |

## 项目结构

```
Assets/
├── ChatdollKit/          # 核心 AI 对话框架
│   └── Scripts/
│       ├── AIAvatar.cs       # 主角色控制器（状态机：Idle/Conversation/Sleep）
│       ├── LLM/              # LLM 接入层（Claude / ChatGPT / Gemini）
│       ├── SpeechListener/   # 语音识别（Whisper / Azure / OpenAI / SherpaONNX）
│       ├── SpeechSynthesizer/# 语音合成（多后端）
│       ├── UI/               # 麦克风、消息窗口、摄像头等 UI 组件
│       └── Network/          # WebSocket / HTTP / SocketServer
├── Model/                # VRM 模型文件（.vrm / .prefab）
├── Scenes/               # Unity 场景
│   └── SampleScene.unity
├── StreamingAssets/      # 运行时加载的模型文件
│   ├── sherpa-onnx/      # 离线语音模型
│   └── Whisper/          # Whisper 模型权重
├── AnimeGirlIdleAnimations_free/  # 待机动画资源
└── ThirdParty/           # uLipSync 等第三方资源
```

## 快速开始

### 环境要求

- Unity 2022.3 LTS 或更高版本
- macOS / Windows

### 1. 克隆与打开项目

```bash
git clone <repo-url>
```

在 Unity Hub 中打开项目根目录，Unity 会自动还原 Package Manager 依赖。

### 2. 配置 LLM

在 Inspector 中选择 `AIAvatar` 组件，挂载对应的 LLM Service：

- **Claude**：`Assets/ChatdollKit/Scripts/LLM/Claude/ClaudeService.cs`，填入 `ANTHROPIC_API_KEY`
- **ChatGPT**：`Assets/ChatdollKit/Scripts/LLM/ChatGPT/ChatGPTService.cs`，填入 `OPENAI_API_KEY`
- **Gemini**：`Assets/ChatdollKit/Scripts/LLM/Gemini/GeminiService.cs`，填入 `GOOGLE_API_KEY`

### 3. 配置语音

**STT（语音转文字）**：
- 离线：SherpaONNX 模型放在 `StreamingAssets/sherpa-onnx/`
- 云端：在 `WhisperCppSpeechListener` 或 `OpenAISpeechListener` 填入 API Key

**TTS（文字转语音）**：
- 本地服务：启动 [Voicevox](https://voicevox.hiroshiba.jp/) 或 [StyleBertVITS2](https://github.com/litagin02/Style-Bert-VITS2)，默认端口 `50021` / `5000`
- 离线：SherpaONNX TTS 模型放在 `StreamingAssets/sherpa-onnx/`

### 4. 加载 VRM 模型

将 `.vrm` 文件放入 `Assets/Model/`，Unity 会自动通过 UniVRM 导入。在场景中使用已生成的 Prefab。

## AI 辅助开发工作流

项目集成了 **Unity MCP**（Model Context Protocol）服务，让 AI 编程助手可以直接操作 Unity Editor。

### 工作原理

```
AI 助手（Claude Code / Cursor）
        │  MCP 协议（HTTP localhost:25776）
        ▼
  Unity MCP Server（运行在 Unity Editor 内）
        │
        ▼
  Unity Editor API（场景/对象/组件/动画/资源）
```

### 在 Claude Code 中使用

Claude Code 已通过项目 `.claude/` 目录预配置了全套 Unity MCP 技能，包括：

| 技能类别 | 示例操作 |
|---------|---------|
| 场景管理 | 打开/保存/切换场景 |
| GameObject | 创建、查找、修改、设置父子关系 |
| 组件 | 添加/删除/修改任意组件属性 |
| 动画 | 创建/修改 AnimationClip 和 AnimatorController |
| 资源 | 查找、复制、移动、删除资源 |
| Prefab | 打开/修改/保存 Prefab |
| 截图 | Scene View / Game View / Camera 截图 |
| 脚本 | 读取/创建/更新 C# 脚本并自动编译 |
| 日志 | 读取 Unity Console 日志用于调试 |

**前置条件**：Unity Editor 必须处于运行状态，MCP Server 才能响应。

### 在 Cursor 中使用

`.cursor/mcp.json` 已配置好 MCP 连接：

```json
{
  "mcpServers": {
    "ai-game-developer": {
      "type": "http",
      "url": "http://localhost:25776"
    }
  }
}
```

在 Cursor 中直接用自然语言描述需求，例如：
- *"给 AIAvatar 添加一个新的 Idle 动画状态"*
- *"修改对话超时时间为 15 秒"*
- *"截个 Game View 的图看看当前效果"*

### 典型开发循环

```
1. 打开 Unity Editor（确保 MCP Server 已启动）
2. 在 AI 助手中描述需求
3. AI 助手调用 MCP 直接修改场景/脚本
4. Unity 自动热重载脚本
5. 在 Game View 中验证效果（可让 AI 截图确认）
6. 迭代
```

## 核心概念

### AIAvatar 状态机

```
Disabled ──► Sleep ◄──► Idle ◄──► Conversation
                         │              │
                    idleTimeout    conversationTimeout
```

- **Idle**：待机状态，播放 idle 动画，等待唤醒词
- **Conversation**：对话状态，激活麦克风，与 LLM 交互
- **Sleep**：休眠状态，静音麦克风，由 `useAutoSleepState` 控制

### 语音管线

```
麦克风 → VAD（声活检测）→ STT（语音识别）→ LLM → TTS（语音合成）→ 口型同步（uLipSync）→ 扬声器
```

## 许可证

- ChatdollKit：MIT License
- UniVRM / UniGLTF：MIT License
- 各 LLM 服务：参照各服务商条款
