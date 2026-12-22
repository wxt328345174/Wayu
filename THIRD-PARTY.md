# 第三方说明

「测试语音」内置两段离线合成并重采样为 16 kHz 的短句。英文使用 eSpeak NG，日文使用 Open JTalk 和 [MMDAgent](https://www.mmdagent.jp/) 的 HTS Voice “Mei”（© 2009–2013 Nagoya Institute of Technology, Department of Computer Science，[CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)）。程序仅包含生成的音频。

瓦语参考了 [Game Translator Lens](https://github.com/xzh329040/game-translator-lens) 的画面行序思路与 [Callout](https://github.com/iStorry/callout) 的音源和断句思路。本版没有复制这两个项目的代码或二进制文件。各依赖及模型保留各自许可，随包文件见 `licenses/`。

| 项目 | 用途与来源 | 许可与随包文件 |
| --- | --- | --- |
| NAudio.Wasapi 与 NAudio.Core 3.0.1 | [Windows 音频采集](https://github.com/naudio/NAudio) | MIT，third_party/NAudio/LICENSE，发布包 licenses/NAudio.txt |
| Silero VAD 6.3 | [发布记录](https://github.com/snakers4/silero-vad/releases/tag/v6.3)与 [PyPI 包](https://pypi.org/project/silero-vad/6.3/)。仅提取 `silero_vad.onnx`，由现有 ONNX Runtime 在本地判断人声。下载包和权重均校验 SHA-256。 | MIT，third_party/Silero/LICENSE，发布包 licenses/Silero.txt |
| RapidOcrNet 4.2.0 | [行识别](https://www.nuget.org/packages/RapidOcrNet/4.2.0)，加载 PP-OCRv6 多语种识别模型 | Apache-2.0，third_party/RapidOcrNet/LICENSE，发布包 licenses/RapidOcrNet.txt |
| PP-OCRv6 多语种 small | [上游模型卡](https://huggingface.co/PaddlePaddle/PP-OCRv6_small_rec) · [RapidOCR 目录与校验值](https://github.com/RapidAI/RapidOCR/blob/v3.10.0/python/rapidocr/default_models.yaml) · [模型许可和署名](https://github.com/RapidAI/RapidOCR/blob/v3.10.0/python/MODEL_LICENSES.md) | Apache-2.0，原权重版权归百度及相应 PaddleOCR 权利人。随包 licenses/PaddleOCR.txt、PaddleOCR-Notice.txt。 |
| ONNX Runtime 1.29.0、System.Numerics.Tensors 9.0.0 | NuGet 运行依赖 | 随包 ONNX、Numerics 许可及声明 |
| SkiaSharp 3.119.1、Clipper2 2.0.0 | NuGet 图形依赖 | 随包 SkiaSharp、Clipper2 许可及声明 |
| Vortice.Direct3D11 / DirectX / DXGI 3.8.3，Vortice.Mathematics 2.1.0，SharpGen.Runtime / Runtime.COM 2.4.2-beta | 用系统 DXGI 桌面复制与 D3D11 在 GPU 裁剪后回读选区；NuGet 锁定依赖 | MIT，见 Vortice.Windows.txt、Vortice.Mathematics.txt、SharpGenTools.txt |


`models/zh.onnx` 为 RapidOCR 转换的 `PP-OCRv6_rec_small.onnx`，仅重命名。`zh.txt` 直接从同一模型内嵌的 `character` 元数据导出，未使用模型目录中另列的外部词典或字体。下载地址、模型和导出结果的 SHA-256 固定在 `scripts/Get-Models.ps1`。

[VB-CABLE](https://vb-audio.com/Cable/) 由用户自行下载安装，瓦语不包含驱动、安装程序或其他翻译器代码。

安装版由 [Inno Setup](https://jrsoftware.org/) 6.7.3 制作，使用 [Tools.InnoSetup](https://www.nuget.org/packages/Tools.InnoSetup/6.7.3) 和 [简体中文语言文件](https://github.com/jrsoftware/issrc/blob/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl)。

离线安装版内置以下两个微软原版安装程序，按需安装。ZIP 的 `runtimes/` 目录包含相同文件，缺少运行库时可手动安装。两者保留原始签名并适用各自的许可条款。

- [Microsoft Windows Desktop Runtime 10.0.16 x64](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)　`windowsdesktop-runtime-10.0.16-win-x64.exe`，见 [.NET 许可说明](https://github.com/dotnet/core/blob/main/license-information.md)。
- [Microsoft Visual C++ v14 Redistributable 14.52.37025 x64](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist?view=msvc-170)　`VC_redist.x64.exe`，见 [Visual C++ 再分发条款说明](https://learn.microsoft.com/zh-cn/cpp/windows/redistributing-visual-cpp-files?view=msvc-170)。

内置中英术语表整理自 [Valorant-API](https://valorant-api.com/) 的英文和简体中文名称及常用报点用语。运行时在本地匹配，不访问该站点。

阿里云百炼与腾讯云接口均使用个人账号权限和计费。VALORANT 及相关商标归原权利人所有。本程序无官方背书，不捆绑游戏图像、角色素材或用户截图。
