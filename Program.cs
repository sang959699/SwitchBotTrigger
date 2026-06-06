using System;
using System.Threading.Tasks;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);
var app = builder.Build();

// Configuration Settings
string macAddressStr = builder.Configuration["SwitchBot:MacAddress"] ?? "00:00:00:00:00:00";
ulong targetMacAddress = Convert.ToUInt64(macAddressStr.Replace(":", ""), 16);
string listenUrl = builder.Configuration["SwitchBot:ListenUrl"] ?? "http://0.0.0.0:5000";

// Global Static References for keeping the persistent connection alive
BluetoothLEDevice? globalBleDevice = null;
GattCharacteristic? globalWriteChar = null;
GattCharacteristic? globalNotifyChar = null;
BluetoothLEAdvertisementWatcher? globalWatcher = null;
object connectionLock = new object();
Task<bool>? ongoingConnectionTask = null;
bool isExiting = false;
DateTime lastCommandTime = DateTime.MinValue;

// Channel for queueing BLE commands (enabling async call-and-forget API)
var commandChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
{
    SingleReader = true,
    SingleWriter = false
});

// Console prompt and thread synchronization references
object consoleLock = new object();
bool isPromptActive = false;

// Define Commands
byte[] CMD_TURN_ON = new byte[] { 0x57, 0x01, 0x01 };
byte[] CMD_TURN_OFF = new byte[] { 0x57, 0x01, 0x02 };

// HTTP Endpoint 1: Turn On the Switch (From iOS Shortcut)
app.MapPost("/api/switch/on", () =>
{
    PrintLog("[API Request] Received Turn ON command. Queueing...");
    commandChannel.Writer.TryWrite(CMD_TURN_ON);
    return Results.Ok(new { message = "Turn ON command queued." });
});

// HTTP Endpoint 2: Turn Off the Switch (From iOS Shortcut)
app.MapPost("/api/switch/off", () =>
{
    PrintLog("[API Request] Received Turn OFF command. Queueing...");
    commandChannel.Writer.TryWrite(CMD_TURN_OFF);
    return Results.Ok(new { message = "Turn OFF command queued." });
});

// Start the background connection task immediately on server boot (populates GATT cache once, then disconnects to save battery)
_ = Task.Run(async () =>
{
    lastCommandTime = DateTime.UtcNow;
    await EnsureConnectedAsync();
    
    // Disconnect after 5 seconds of idle on boot
    await Task.Delay(5000);
    lock (connectionLock)
    {
        if (commandChannel.Reader.Count == 0 && globalBleDevice != null && ongoingConnectionTask == null)
        {
            PrintLog("[Boot Idle] Disconnecting after initial boot connection to save battery...");
            WipeConnection();
        }
    }
});

// Start the queue consumer loop (with an idle-disconnect feature to preserve battery)
_ = Task.Run(async () =>
{
    var reader = commandChannel.Reader;
    while (await reader.WaitToReadAsync())
    {
        while (reader.TryRead(out var command))
        {
            string commandName = command == CMD_TURN_ON ? "ON" : "OFF";
            PrintLog($"[Queue] Processing command: {commandName}...");
            bool success = await ExecuteCommandWithRetry(command);
            lastCommandTime = DateTime.UtcNow;
            PrintLog($"[Queue] Command execution finished. Success: {success}");
        }

        // When the queue becomes empty, schedule an idle timeout to disconnect and preserve battery
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000); // Wait 5 seconds of idle time
            lock (connectionLock)
            {
                if (commandChannel.Reader.Count == 0 && 
                    globalBleDevice != null && 
                    ongoingConnectionTask == null &&
                    (DateTime.UtcNow - lastCommandTime).TotalSeconds >= 4.9)
                {
                    PrintLog("[Idle Timeout] No commands received for 5 seconds. Disconnecting to preserve SwitchBot battery...");
                    WipeConnection();
                }
            }
        });
    }
});

// Start the Web API Server in a separate background thread listening to the network
_ = Task.Run(async () =>
{
    try
    {
        await app.RunAsync(listenUrl);
    }
    catch (Exception ex)
    {
        PrintLog("=========================================================");
        PrintLog($" [CRITICAL ERROR] Web API Server failed to start on {listenUrl}");
        PrintLog($" Details: {ex.Message}");
        PrintLog("=========================================================");
    }
});

Console.WriteLine("=========================================================");
Console.WriteLine(" SwitchBot Hybrid API & Console Server is running...");
Console.WriteLine($" Target Device MAC: {macAddressStr}");
Console.WriteLine($" API Listening on : {listenUrl}");
Console.WriteLine("=========================================================");
Console.WriteLine(" [Console Input Enabled] You can now type directly here:");
Console.WriteLine(" -> Type 'on' and press Enter to turn ON");
Console.WriteLine(" -> Type 'off' and press Enter to turn OFF");
Console.WriteLine(" -> Type 'scan' and press Enter to scan for nearby BLE devices");
Console.WriteLine(" -> Type 'exit' to shut down the server");
Console.WriteLine("=========================================================\n");

// Core Loop: Keep the main thread alive and read commands directly from the Console window
while (true)
{
    isPromptActive = true;
    Console.Write("Enter Command > ");
    string? input = Console.ReadLine()?.Trim().ToLower();
    isPromptActive = false;

    if (input == "exit")
    {
        Console.WriteLine("Stopping server and closing connections...");
        isExiting = true;
        WipeConnection();
        StopBackgroundWatcher();
        break;
    }
    else if (input == "on")
    {
        Console.WriteLine("[Console Action] Queueing Turn ON...");
        commandChannel.Writer.TryWrite(CMD_TURN_ON);
    }
    else if (input == "off")
    {
        Console.WriteLine("[Console Action] Queueing Turn OFF...");
        commandChannel.Writer.TryWrite(CMD_TURN_OFF);
    }
    else if (input == "scan")
    {
        Console.WriteLine("[Console Action] Scanning for BLE advertisements for 15 seconds...");
        _ = Task.Run(async () =>
        {
            var watcher = new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher();
            watcher.Received += (w, args) =>
            {
                string mac = string.Join(":", 
                    Enumerable.Range(0, 6)
                        .Select(i => ((args.BluetoothAddress >> (40 - i * 8)) & 0xFF).ToString("X2"))
                );
                string name = string.IsNullOrEmpty(args.Advertisement.LocalName) ? "[Unknown]" : args.Advertisement.LocalName;
                Console.WriteLine($"  [Scan] MAC: {mac} | Name: {name} | RSSI: {args.RawSignalStrengthInDBm} dBm");
            };
            watcher.Start();
            await Task.Delay(15000);
            watcher.Stop();
            Console.WriteLine("[Console Action] BLE Scan complete.");
        });
    }
    else if (!string.IsNullOrEmpty(input))
    {
        Console.WriteLine("Unknown command. Please type 'on', 'off', 'scan', or 'exit'.");
    }
}

// Reusable runner that handles auto-reconnection
async Task<bool> ExecuteCommandWithRetry(byte[] commandBytes)
{
    for (int i = 0; i < 2; i++)
    {
        if (await EnsureConnectedAsync())
        {
            try
            {
                var writer = new DataWriter();
                writer.WriteBytes(commandBytes);

                GattWriteResult writeResult = await globalWriteChar!.WriteValueWithResultAsync(writer.DetachBuffer());

                if (writeResult.Status == GattCommunicationStatus.Success)
                {
                    PrintLog("Command executed instantly via BLE session!");
                    return true;
                }
                
                PrintLog($"Command writing failed. Status: {writeResult.Status}. Forcing reconnect...");
            }
            catch (Exception ex)
            {
                PrintLog($"Error sending command: {ex.Message}. Forcing reconnect...");
            }
            
            WipeConnection();
        }
        await Task.Delay(300); 
    }
    return false;
}

// Connection manager and background radar
async Task<bool> EnsureConnectedAsync()
{
    if (globalBleDevice != null && globalWriteChar != null && 
        globalBleDevice.ConnectionStatus == BluetoothConnectionStatus.Connected)
    {
        return true; 
    }

    Task<bool> localTask;
    lock (connectionLock)
    {
        if (ongoingConnectionTask != null)
        {
            localTask = ongoingConnectionTask;
        }
        else
        {
            ongoingConnectionTask = ConnectInternalAsync();
            localTask = ongoingConnectionTask;
        }
    }

    try
    {
        return await localTask;
    }
    finally
    {
        lock (connectionLock)
        {
            if (ongoingConnectionTask == localTask)
            {
                ongoingConnectionTask = null;
            }
        }
    }
}

async Task<bool> ConnectInternalAsync()
{
    Guid serviceUuid = new Guid("cba20d00-224d-11e6-9fb8-0002a5d5c51b");
    Guid writeCharacteristicUuid = new Guid("cba20002-224d-11e6-9fb8-0002a5d5c51b");
    Guid notifyCharacteristicUuid = new Guid("cba20003-224d-11e6-9fb8-0002a5d5c51b");

    WipeConnection(); 

    // --- FAST PATH: Try direct connection first via Cached Mode ---
    PrintLog("Attempting rapid direct connection to SwitchBot...");
    try
    {
        var deviceRef = await BluetoothLEDevice.FromBluetoothAddressAsync(targetMacAddress);
        if (deviceRef != null)
        {
            var serviceResult = await deviceRef.GetGattServicesAsync(BluetoothCacheMode.Cached);
            if (serviceResult.Status == GattCommunicationStatus.Success && serviceResult.Services.Count > 0)
            {
                GattDeviceService? targetService = serviceResult.Services.FirstOrDefault(s => s.Uuid == serviceUuid);
                if (targetService != null)
                {
                    var charResult = await targetService.GetCharacteristicsAsync(BluetoothCacheMode.Cached);
                    if (charResult.Status == GattCommunicationStatus.Success)
                    {
                        GattCharacteristic? writeChar = charResult.Characteristics.FirstOrDefault(c => c.Uuid == writeCharacteristicUuid);
                        GattCharacteristic? notifyChar = charResult.Characteristics.FirstOrDefault(c => c.Uuid == notifyCharacteristicUuid);

                        if (writeChar != null && notifyChar != null)
                        {
                            globalWriteChar = writeChar;
                            globalNotifyChar = notifyChar;
                            globalNotifyChar.ValueChanged += OnNotificationReceived;
                            
                            var notifyStatus = await globalNotifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
                            if (notifyStatus == GattCommunicationStatus.Success)
                            {
                                globalBleDevice = deviceRef;
                                globalBleDevice.ConnectionStatusChanged += OnConnectionStatusChanged;
                                PrintLog("Rapid connection established!");
                                return true;
                            }
                        }
                    }
                }
            }
        }
    }
    catch (Exception ex)
    {
        PrintLog($"[Fast Path Info] Direct connection bypass failed: {ex.Message}. Falling back to discovery protocol...");
    }

    // Clean up fast path attempts if they failed partially
    WipeConnection();

    // --- SLOW PATH: Caching / Scanning Fix ---
    PrintLog("Establishing fresh, persistent BLE session with SwitchBot (Slow Path)...");
    try
    {
        // Windows BLE caching fix: Start a watcher to discover/cache the advertising device first before connecting.
        var tcs = new TaskCompletionSource<bool>();
        var watcher = new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher();
        watcher.ScanningMode = Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode.Active;
        watcher.Received += (w, args) =>
        {
            if (args.BluetoothAddress == targetMacAddress)
            {
                tcs.TrySetResult(true);
            }
        };

        watcher.Start();
        var delayTask = Task.Delay(25000); // 25 seconds (extended for long-distance stability)
        var completedTask = await Task.WhenAny(tcs.Task, delayTask);
        watcher.Stop();

        bool advertisementFound = (completedTask == tcs.Task);

        if (!advertisementFound)
        {
            PrintLog("[Connection Warning] SwitchBot advertisement not detected within 25s. Trying direct cache lookup...");
        }
        else
        {
            PrintLog("[Connection] SwitchBot advertisement detected in range! Initializing BLE session...");
        }

        var connectTask = BluetoothLEDevice.FromBluetoothAddressAsync(targetMacAddress).AsTask();
        var timeoutTask = Task.Delay(15000); // 15 seconds connection timeout (extended for long-distance stability)
        var completedConnectTask = await Task.WhenAny(connectTask, timeoutTask);

        if (completedConnectTask == timeoutTask)
        {
            PrintLog("[Connection Failed] Timeout establishing connection to SwitchBot (is it turned off, out of range, or connected to another device?)");
            return false;
        }

        var deviceRef = await connectTask;
        if (deviceRef == null) 
        {
            return false;
        }

        // Give Windows BLE stack a brief moment to stabilize the physical connection link, then search services
        await Task.Delay(300);

        GattDeviceServicesResult? serviceResult = null;
        for (int retry = 0; retry < 5; retry++)
        {
            serviceResult = await deviceRef.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            if (serviceResult.Status == GattCommunicationStatus.Success && serviceResult.Services.Count > 0)
            {
                break;
            }
            await Task.Delay(150); // Small backoff before retry
        }

        if (serviceResult == null || serviceResult.Status != GattCommunicationStatus.Success || serviceResult.Services.Count == 0)
        {
            return false;
        }

        GattDeviceService? targetService = serviceResult.Services.FirstOrDefault(s => s.Uuid == serviceUuid);
        if (targetService == null)
        {
            return false;
        }

        GattCharacteristicsResult charResult = await targetService.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        globalWriteChar = charResult.Characteristics.FirstOrDefault(c => c.Uuid == writeCharacteristicUuid);
        globalNotifyChar = charResult.Characteristics.FirstOrDefault(c => c.Uuid == notifyCharacteristicUuid);

        if (globalWriteChar == null || globalNotifyChar == null)
        {
            return false;
        }

        globalNotifyChar.ValueChanged += OnNotificationReceived;
        GattCommunicationStatus notifyStatus = await globalNotifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (notifyStatus != GattCommunicationStatus.Success)
        {
            PrintLog($"[Connection Warning] Failed to enable notifications. Status: {notifyStatus}");
        }
        
        // Hook the disconnection alert and assign reference ONLY after the session is successfully built
        globalBleDevice = deviceRef;
        globalBleDevice.ConnectionStatusChanged += OnConnectionStatusChanged;

        // Stop background watcher since we are now connected
        StopBackgroundWatcher();

        PrintLog("Persistent session built. Ready to receive triggers.");
        return true;
    }
    catch (Exception ex)
    {
        PrintLog($"Failed to build connection: {ex.Message}");
        WipeConnection();
        return false;
    }
}

void OnConnectionStatusChanged(BluetoothLEDevice device, object args)
{
    if (device.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
    {
        PrintLog("[Radar Alert] SwitchBot physically disconnected. Initiating background auto-reconnection and cache-warming...");
        WipeConnection();
    }
}

void WipeConnection()
{
    if (globalNotifyChar != null)
    {
        try { globalNotifyChar.ValueChanged -= OnNotificationReceived; } catch { }
        globalNotifyChar = null;
    }
    globalWriteChar = null;
    if (globalBleDevice != null)
    {
        try { globalBleDevice.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
        try { globalBleDevice.Dispose(); } catch { }
        globalBleDevice = null;
    }
    
    StartBackgroundWatcher();
    
    GC.Collect();
}

void OnNotificationReceived(GattCharacteristic sender, GattValueChangedEventArgs args)
{
    try
    {
        var reader = DataReader.FromBuffer(args.CharacteristicValue);
        byte[] data = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(data);
        
        string hex = BitConverter.ToString(data).Replace("-", " ");
        
        if (data.Length >= 3)
        {
            byte statusByte = data[0];
            byte batteryByte = data[1];
            byte stateByte = data[2];

            string statusText = statusByte switch
            {
                0x01 => "Success",
                0x03 => "Busy",
                0x07 => "Encrypted (Password Required)",
                0x09 => "Wrong Password",
                _ => $"Unknown Status (0x{statusByte:X2})"
            };

            int batteryLevel = batteryByte;
            
            bool isSwitchMode = (stateByte & 0x80) != 0;
            bool isOn = (stateByte & 0x10) != 0;

            string modeText = isSwitchMode ? "Switch Mode" : "Press Mode";
            string stateText = isSwitchMode ? (isOn ? "ON" : "OFF") : "N/A";

            PrintLog($"[Notification] Status: {statusText} | Battery: {batteryLevel}% | Mode: {modeText} | State: {stateText} [Raw: {hex}]");
        }
        else
        {
            PrintLog($"[Notification Received] Data: {hex}");
        }
    }
    catch (Exception ex)
    {
        PrintLog($"[Notification Error] Error reading value: {ex.Message}");
    }
}

void PrintLog(string message)
{
    lock (consoleLock)
    {
        try
        {
            if (isPromptActive)
            {
                // Clear the current line (prompt "Enter Command > ")
                Console.Write("\r" + new string(' ', 40) + "\r");
                Console.WriteLine(message);
                Console.Write("Enter Command > ");
            }
            else
            {
                Console.WriteLine(message);
            }
        }
        catch
        {
            Console.WriteLine(message);
        }
    }
}

void StartBackgroundWatcher()
{
    if (isExiting) return;
    lock (connectionLock)
    {
        if (globalWatcher != null) return;
        
        globalWatcher = new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher();
        globalWatcher.ScanningMode = Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode.Active;
        globalWatcher.Received += OnWatcherReceived;
        try
        {
            globalWatcher.Start();
            PrintLog("[Cache Warm] Background BLE Advertisement Watcher started.");
        }
        catch (Exception ex)
        {
            PrintLog($"[Cache Warm Error] Could not start background watcher: {ex.Message}");
            globalWatcher = null;
        }
    }
}

void StopBackgroundWatcher()
{
    lock (connectionLock)
    {
        if (globalWatcher != null)
        {
            try 
            {
                globalWatcher.Stop();
                globalWatcher.Received -= OnWatcherReceived;
            } 
            catch { }
            globalWatcher = null;
            PrintLog("[Cache Warm] Background BLE Advertisement Watcher stopped.");
        }
    }
}

void OnWatcherReceived(Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher sender, Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementReceivedEventArgs args)
{
    if (args.BluetoothAddress == targetMacAddress)
    {
        // Device advertisement detected! Windows BLE stack automatically caches this advertisement.
        // We do NOT establish a connection here to preserve the SwitchBot's battery.
    }
}