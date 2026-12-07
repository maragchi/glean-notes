# 拾字 Glean

本地纯文本笔记 / 随手记录工具。Windows 桌面应用，宿主为 .NET 9（Windows Forms），内嵌 WebView2，编辑器内核为 CodeMirror 6。
是早先 MemoPad Enhanced（Scintilla 版）的 CM6 重写版，界面与交互按自用习惯打磨。

## 功能特性

- **多标签**：打开/新建笔记各占一个标签，标签显示文件名或正文首行预览，未保存有脏标。
- **三栏布局**：左侧笔记（置顶 / 归档 / 批量操作 / 最近），中间标签栏与正文，底部快速记录输入框。
- **图片粘贴与图片块**：Ctrl+V 或右键粘贴截图自动落盘到 `attachments\`；图片块支持复制位图、另存为、删除整行；选中图片有蓝框 +「已选中」标记，点击图片可放大预览。
- **双向链接**：正文用 `[[笔记名]]` 互链；当前笔记底部显示「被引用 N」反向链接栏，点击即可跳转并定位高亮。
- **彩虹着色**：每行一色，循环七色。
- **标记高亮 / 折叠**：选中文本可打五色高亮；段落可折叠收起与展开。
- **编辑体验**：查找跳转、撤销重做、剪切复制粘贴、行间距、字体字号、缩放比例记忆。
- **保存与备份**：编辑后自动保存；写回前留 `.bak` 兜底；笔记目录适配本机坚果云同步盘，无云盘时回退本机目录。

## 运行环境

- Windows x64
- .NET 9 SDK（开发构建用）；发布版为自包含单文件 exe，目标机器无需预装运行时。

## 构建

前端依赖打包成 `src/WebAssets/bundle.js`：

```powershell
cd web
npm install
npm run build
```

编译：

```powershell
dotnet build MemoPadCm6.csproj -c Release
```

单文件自包含发布：

```powershell
dotnet publish MemoPadCm6.csproj -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish
```

## 目录结构

```
MemoPadCm6.csproj        # .NET 工程（AssemblyName=Glean）
app.ico                   # 应用图标
src/
  MainForm.cs             # 主窗体、WebView2 宿主与前后端消息协议
  Services/               # 设置 / 标记存储 / 文本文件读写
  WebAssets/              # 编辑器页面产物（bundle.js、editor.html）
web/
  src/main.js             # 编辑器前端：CM6 扩展、图片块、双向链接、着色等
  package.json            # 前端依赖与 esbuild 打包脚本
```

## 数据存放

- 笔记正文：本机坚果云同步盘下的「笔记」目录（含 `attachments\` 图片附件）。
- 应用配置：`%APPDATA%\MemoPadCm6\settings.json`。

## 许可说明

个人自用学习项目。仓库内代码不附带第三方源码；运行时依赖的 WebView2、CodeMirror 6 等组件遵循其各自开源许可。
