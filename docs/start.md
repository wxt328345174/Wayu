# 安装瓦语和配置 API

[首页](../README.md) · [文字聊天](chat.md) · [队友语音](voice.md) · [中译英](dictation.md)

## 下载和打开

瓦语适用于 **Windows 11 x64**。在[下载页](https://github.com/wxt328345174/Wayu/releases/latest)的 **Assets** 下选一个文件即可。第一次用，推荐安装版。

1. 如果开着旧版，先右击托盘里的瓦语图标，选「退出瓦语」。运行 [Wayu-0.1.0-Setup.exe](https://github.com/wxt328345174/Wayu/releases/download/v0.1.0/Wayu-0.1.0-Setup.exe)。请确认文件来自本项目的发布页。当前版本没有代码签名，Windows 可能显示「未知发布者」，可先[核对文件校验值](faq.md#怎么核对下载的文件)。
2. 按提示授予管理员权限。安装程序会列出缺少的运行库，点「安装」后从微软下载并校验，再安装。已满足要求的组件会跳过。如果提示需要重启，先保存工作再重启电脑。
3. 从开始菜单打开「瓦语」。运行时也需要管理员权限。每次启动时，翻译都会先暂停。

同一时间只能打开一个版本。安装版和 ZIP 版共用本机设置，换版本后请看一下左下角的版本号。

### 用 ZIP 解压运行

已经装好运行库，或者想把程序放在自己的文件夹里，可以选 [Wayu-0.1.0-win-x64.zip](https://github.com/wxt328345174/Wayu/releases/download/v0.1.0/Wayu-0.1.0-win-x64.zip)。

- 先安装 [.NET 10 桌面运行时 x64](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 和 [Visual C++ v14 x64 运行库](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist?view=msvc-170)。.NET 下载页请找 **Desktop Runtime**，选 **Windows x64**。如果安装版下载运行库时网络中断，也可以用这两个链接手动安装后再试。
- 右击 ZIP，选「全部解压」，运行文件夹里的 `Wayu.exe`。保留旁边的 DLL、`models` 和 `support` 文件夹。想从桌面打开，可以给程序建个快捷方式。

## 连接腾讯云 TokenHub

翻译和语音转写使用你自己的腾讯云账号，可能产生费用。测试接口也可能计费。

1. 首次使用腾讯云，请按[快速入门](https://cloud.tencent.com/document/product/1823/130058)完成实名认证并开通 TokenHub。
2. 打开 [API Key 管理](https://console.cloud.tencent.com/tokenhub/apikey?regionId=1)，地域选 **广州**，点「创建 API Key」。瓦语连接的是[广州接口](https://cloud.tencent.com/document/product/1823/130078)，其他地域的密钥不能跨区使用。
3. 给瓦语单独建一个 Key。限定访问范围时，勾选翻译模型 `hy-mt3-lite`。要用队友语音、本人语音或中译英，还要勾选 `hy-asr-3.0`。改用 Plus 翻译时，请给 `hy-mt3-plus` 开权限。[查看创建步骤](https://cloud.tencent.com/document/product/1823/130090)
4. 复制完整的 **API Key**。在瓦语「翻译设置 → TokenHub」的「API 密钥」里粘贴，点「保存密钥」。看到「已保存」就可以了，输入框会清空。**Key ID** 只用来查账，填在这里无法翻译。
5. 点「测试翻译」，确认能返回中文。用语音时再点「测试语音」，确认能返回英文。这一步使用 Windows 合成的声音，不会打开麦克风，也不会检查队友声道。

## 开始翻译

第一次打开时四项功能都已勾选。**先在主页关掉不用的功能**，否则可能会提示缺少麦克风或 VB-CABLE。

- **看英文聊天**　只保留「文字聊天」就可以先试。默认读主屏左下角，让完整的聊天记录露出来。位置不对时[手动框选](chat.md#手动框选)。
- **听队友**　先[设置 VB-CABLE 和耳机](voice.md#接好队友声道)，确保瓦语暂停时也能听见队友。
- **说中文发英文**　勾选「中译英」，在「翻译设置 → 语音」选好麦克风。只想用这个功能时，请关掉「本人语音」。[查看按键用法](dictation.md)
- **给自己的英文加字幕**　勾选「本人语音」，[设置麦克风和开麦键](voice.md#本人语音)。

点右上角「开始翻译」或按启停快捷键。第一条译文出现前，字幕框会留空。切换窗口和关掉游戏都不会停止采集。要暂停，点「暂停翻译」或按启停快捷键。

忘了按哪个键，可以到「翻译设置 → 快捷键」查看当前设置。[查看默认快捷键](../README.md#默认快捷键)

请保管好密钥，别把它贴到群聊或问题反馈里。[查看上传范围和费用](privacy.md)
