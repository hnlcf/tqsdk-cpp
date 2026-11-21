# Board fonts

- `roboto-*.woff2`：Roboto（Apache-2.0），由本机 `/usr/share/fonts/google-roboto/*.ttf` 转换，许可证见 `LICENSE-ROBOTO.txt`。
- `simsun.woff2`：从本机用户提供的 SimSun (`simsun.ttc`) 提取并按 GB2312 + 界面文案子集化。SimSun 是 Microsoft 的专有字体，仓库公开分发前必须自行确认授权；`board/scripts/prepare-fonts.sh` 记录了可复现的本地生成步骤。

`font-display: swap` 保证字体文件缺失时先使用系统 CJK fallback，不会出现空白窗口。
