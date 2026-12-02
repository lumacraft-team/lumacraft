# LumaCraft Studio 安装包

Windows 端不要求单文件 exe；推荐发布为**多文件程序目录**（exe + 多个 dll + ONNX Runtime/SkiaSharp 原生库），再用 Inno Setup 打成 `setup.exe` 自解压/安装包。

## 1. 发布多文件目录

```powershell
cd D:/AI/ICT/windows
powershell -ExecutionPolicy Bypass -File scripts/publish-windows.ps1
```

输出：`windows/dist/LumaCraft-Studio/`

- 默认 `win-x64` 自包含发布（机器无需预装 .NET 运行时，体积较大）；
- 加 `-FrameworkDependent` 可生成依赖 .NET 运行时的轻量版本；
- `PublishSingleFile=false`，保留多个 DLL，便于排查和替换原生依赖；
- 不包含 ONNX 模型权重，首次使用时由模型管理器下载/校验；CUDA/cuDNN 仍由用户机器提供，缺失时回退 CPU。

## 2. 生成 setup.exe

本项目已把 Inno Setup 7 安装到项目内（不占用 C 盘）：

```
.buildtools/inno-setup/ISCC.exe
```

`build-installer.ps1` 会优先使用该路径。直接运行：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1
```

输出：`windows/dist/installer/LumaCraft-Studio-Setup.exe`

安装包特性：
- 按用户安装到 `%LOCALAPPDATA%\Programs\LumaCraft Studio`（不需要管理员）；
- 包含全部 DLL/原生库/预设工作流/catalog.json；
- 开始菜单/可选桌面快捷方式、卸载入口；
- 许可证页；
- 用户设置、模型、工作流、导出目录默认保留，不随卸载删除。

如果项目内 Inno Setup 缺失，可重新下载安装到 `.buildtools/inno-setup`；也可用便携 ZIP：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -PortableZipFallback
```

## 3. 注意

- 不要把 `models/*.onnx` 权重、NVIDIA 专有二进制打进安装包；
- 安装包只写程序目录，用户数据在 `%LOCALAPPDATA%\LumaCraft`；
- 文件关联由设置页按用户注册 HKCU，不静默改默认应用；
- 安装包构建不依赖 Python。
