# 蓝色星原：旅谣 · 日服简体中文工具

这个本地版本基于 [AzurPromiliaJP2TC v1.2](https://github.com/idiotbaka/AzurPromiliaJP2TC/tree/v1.2-TC3332297)。它读取已安装国服的官方简体文本、静态界面文案、启动文本和字体，支持国服的 00 资源清单命名。

简体中文版由 [Tuz1sa](https://github.com/Tuz1sa) 发起和维护，GPT 协助开发。原项目作者为 [idiotbaka](https://github.com/idiotbaka)。

## 使用

1. 退出日服游戏和启动器。如果之前应用过繁体中文补丁，请先用原繁中工具还原日文原版。
2. 运行 AzurPromiliaJP2CN.exe。电脑需要 64 位 .NET 8 桌面运行时。
3. 如果工作目录已有准备好的 LanguagePack，可直接确认日服目录并点击「应用简体中文补丁」。提取或更新语言包时，先选择包含 AzurPromilia_Data 的国服游戏目录。
4. 更新日服前，可用本工具的「还原为日文原版」。请保留本工具目录里的 Backup。

工具将语言包、备份和暂存文件保存在工作目录。此仓库只包含源代码。原项目及许可见 LICENSE。

## 构建与准备语言包

用 .NET 8 SDK 运行 `dotnet publish AzurPromiliaJP2TC.csproj -c Release`。程序输出名为 `AzurPromiliaJP2CN.exe`。

国服原始字体较大。重新提取后，在程序空闲时用已安装 `fonttools` 的 Python 运行 `python tools/fit_language_pack_fonts.py <LanguagePack路径>`。脚本按这次提取的文本保留已有字形，并更新语言包校验值。发布目录中随附的语言包已完成这一步。
