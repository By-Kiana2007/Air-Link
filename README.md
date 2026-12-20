# Air Link

Air Link 是一款 Windows 无线外设监控工具，用于查看蓝牙及部分 2.4 GHz 外设的连接状态和电量。

## 功能

- 查看设备连接状态、电量和最近更新时间。
- 支持设备别名、系统托盘和低电量提醒。
- 支持部分设备的接收器状态读取；可用信息取决于设备和系统。

## 构建

需要 Windows 和 .NET 10 SDK。在项目目录运行：

```powershell
dotnet build StarPeripheral.csproj
dotnet run --project StarPeripheral.csproj
```

本项目使用 WPF 和 Windows API。
