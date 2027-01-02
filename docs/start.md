# 安装瓦语和配置 API

[首页](../README.md) · [文字聊天](chat.md) · [队友语音](voice.md) · [按键翻译](dictation.md)

## 下载和打开

瓦语适用于 **Windows 10（2004 及以上）/ Windows 11 x64**。在[下载页](https://github.com/wxt328345174/Wayu/releases/latest)的 **Assets** 下选一个文件即可。第一次用，推荐安装版。

运行 [Wayu-0.7.6-Setup.exe](https://github.com/wxt328345174/Wayu/releases/download/v0.7.6/Wayu-0.7.6-Setup.exe)。程序未签名，若显示「未知发布者」，请先[核对文件](faq.md#怎么核对下载的文件)。确认后按提示授予管理员权限，安装完成后从开始菜单打开「瓦语」。

安装版只在缺少运行库时从微软官方下载，校验 SHA-256 后安装。已满足要求的电脑会跳过下载。ZIP 不含运行库。无法联网时，可先用飞书教程中的离线运行库包 `Wayu-Runtime-Setup.exe` 或微软官方安装程序补齐。安装版和 ZIP 均自带可选的 SAR 驱动。只看文字可跳过 SAR，首次使用不会弹出安装引导。每次打开瓦语时翻译都处于暂停状态。

<details>
<summary>自行解压运行 ZIP</summary>

### 用 ZIP 解压运行

想把程序放在自己的文件夹里，可以选 [Wayu-0.7.6-win-x64.zip](https://github.com/wxt328345174/Wayu/releases/download/v0.7.6/Wayu-0.7.6-win-x64.zip)。

1. 右击 ZIP，选「全部解压」。压缩包里没有 `runtimes/` 文件夹。
2. 确认已安装 .NET 10 桌面运行时 x64 和 Visual C++ v14 x64 运行库。缺少时，先用微软官方安装程序或飞书教程中的 `Wayu-Runtime-Setup.exe` 补装。
3. 运行解压目录里的 `Wayu.exe`。保留旁边的 DLL、`models`、`drivers` 和 `support` 文件夹。需要虚拟声卡时按应用内提示安装，不需再下载。想从桌面打开，可以给程序建个快捷方式。

</details>

## 模型配置

打开「模型配置」。只看文字时，语音识别显示「未启用（可跳过）」。要听队友或说中文，再按默认组合配置[百炼语音识别](#连接阿里云百炼)。

## 连接 DeepSeek

在「翻译」保留 DeepSeek 和 `deepseek-flash`，点「获取密钥」进入 [DeepSeek 开放平台](https://platform.deepseek.com/api_keys)。复制完整 API Key，填回卡片，点「保存」。可点「测试翻译」检查连接，测试本身不会自动保存，测通后可点「保存此配置」直接保存。

想换组合，在顶部「快速方案」选择默认组合、全百炼、全硅基流动或全 DeepSeek。切换只改草稿。检查翻译、语音识别和语音输出的配置，在离开页面时点「保存并继续」。收起到托盘会保留未保存的草稿。

两项使用同一厂商和相同地址时，先保存有密钥的卡片，再在另一张空卡点「使用翻译密钥」或「使用语音识别密钥」并保存。以后更换密钥需分别修改。DeepSeek ASR 自动判断语种，不接收语种提示或游戏热词。

## 连接阿里云百炼

只看文字聊天可跳过。在「语音识别」选择阿里云百炼（北京），保留 `qwen-audio-3.1-asr-flash`。点「获取密钥」，将北京地域的「业务空间 ID」和 API 密钥直接填在卡片上，无需展开高级设置。点「测试语音」，通过后保存。

两项都用同一百炼空间时，若目标卡片的业务空间为空，点「使用翻译的百炼配置」或「使用语音的百炼配置」一并复用空间和密钥，再保存。

<details>
<summary>配置腾讯云广州密钥</summary>

## 连接腾讯云 TokenHub

1. 按[快速入门](https://cloud.tencent.com/document/product/1823/130058)开通 TokenHub。打开 [API Key 管理](https://console.cloud.tencent.com/tokenhub/apikey?regionId=1)，地域选 **广州**，点「创建 API Key」。[广州接口](https://cloud.tencent.com/document/product/1823/130078)需要同一地域的密钥。

为所用模型授权，填完整 API Key 并保存，别填 Key ID。开启「同时识别日语」并使用队友语音时，腾讯云语音识别不可用，可改用百炼。

</details>

<details>
<summary>配置硅基流动中国站</summary>

## 连接硅基流动

在[硅基流动中国站](https://cloud.siliconflow.cn/account/ak)创建 API Key，选择列表中的模型，填入密钥后保存。两款语音模型自动判断语种，不接收热词。

</details>

<details>
<summary>查看全部候选和推荐标记</summary>

## 推荐模型列表

| 服务厂商 | 翻译模型 | 语音识别模型 |
| --- | --- | --- |
| 阿里云百炼（北京） | `qwen-flash`（推荐）、`qwen3.7-flash`（推荐）、`qwen3.8-flash`（推荐）、`qwen-mt-flash` | `qwen-audio-3.1-asr-flash`（推荐）、`qwen3-asr-flash`（推荐） |
| DeepSeek | `deepseek-flash`（推荐）、`deepseek-v4-pro`（推荐） | DeepSeek ASR |
| 腾讯云 TokenHub（广州） | `hy-mt3-pro`、`hy4-flash`（推荐）、`hy-mt3-lite` | `hy-asr-3.0` |
| 硅基流动 | `deepseek-ai/DeepSeek-V4.1-Flash`（推荐）、`tencent/Hunyuan-MT-7B`（免费） | `Qwen/Qwen3-ASR-1.7B`、`FunAudioLLM/SenseVoiceSmall`（免费） |

</details>

## 开始翻译

回主页，按底部提示点「去填写」「去配置」「去选择」或「去应用」。只开文字时可直接用主屏左下角的[聊天选区](chat.md)。用语音时先选好[队友声道](voice.md)或[本人麦克风](dictation.md)。

在主页点翻译模型或语音模型一行，可直接打开对应配置。点「开始翻译」或按[启停快捷键](../README.md#默认快捷键)。检测时再按一次可取消。按钮变成「暂停翻译」表示已开始，若仍暂停，请按[检测提示](faq.md#为什么没有开始翻译)修复后重试。

**测试和使用云服务前，请查看[隐私与费用](privacy.md)。**
