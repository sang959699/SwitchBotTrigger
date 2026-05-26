# SwitchBotTrigger

A lightweight, hybrid HTTP Web API & Interactive Console Server built in **C# / .NET 10** for Windows. It provides direct local Bluetooth Low Energy (BLE) control of a SwitchBot Bot without requiring an external hub or internet connection.

This tool is designed to run in the background (or interactively) on a Windows host and can be triggered via **iOS Shortcuts**, webhooks, or direct console input.

---

## Key Features

- **Hybrid Mode**: Features both an interactive Command Line Interface (CLI) and an HTTP REST API server running concurrently.
- **Direct BLE Control**: Utilizes native Windows Runtime Bluetooth APIs (`Windows.Devices.Bluetooth`) to connect to your SwitchBot Bot.
- **Robust Auto-Reconnection & Retries**: Maintains a persistent connection when possible and employs a scanning-based caching workaround to wake up and re-establish connection on demand.
- **Real-time Notifications**: Subscribes to the SwitchBot notify characteristic to receive and print responses or status bytes directly to the log.
- **Zero External Hub Required**: Direct communication from your PC to the SwitchBot Bot over Bluetooth.

---

## Architecture & Workarounds

Windows BLE APIs can occasionally suffer from caching issues where a device is reported as offline or out of range unless actively scanned. `SwitchBotTrigger` solves this by:
1. Running a background `BluetoothLEAdvertisementWatcher` to actively scan and discover the SwitchBot's advertising packets.
2. Once the advertisement is detected, it proceeds to connect via `FromBluetoothAddressAsync` and queries services directly uncached.
3. Automatically unsubscribing and cleaning up (disposing) GATT resources upon disconnection to prevent resource leaks.

---

## Setup & Configuration

### Prerequisites
- **OS**: Windows 10 (Build 19041 or later) or Windows 11.
- **Hardware**: Bluetooth BLE adapter.
- **SDK**: [.NET 10.0 SDK](https://dotnet.microsoft.com/download) (for building/running).

### 1. Retrieve the SwitchBot MAC Address
You can find the MAC address of your SwitchBot Bot via:
- The SwitchBot official mobile app (Device Settings -> Device Info).
- Running the `scan` command in the console interface of this application.

### 2. Configuration Files
Create or edit `appsettings.local.json` in the root of the project to add your device configurations (this file is git-ignored to prevent exposing your local setups):

```json
{
  "SwitchBot": {
    "MacAddress": "00:00:00:00:00:00",
    "ListenUrl": "http://0.0.0.0:5000"
  }
}
```

- **`MacAddress`**: The MAC Address of your SwitchBot Bot (colon-separated format).
- **`ListenUrl`**: The binding URL/port for the Web API. Use `http://0.0.0.0:5000` to allow access from other devices on your local network (e.g., iPhone iOS Shortcuts).

---

## Usage

### Running Locally
To compile and run the server immediately:
```bash
dotnet run
```

### Console Interface Commands
Once started, the console remains active for direct user control:

* `on` — Triggers the SwitchBot "Turn ON" command (`57 01 01`).
* `off` — Triggers the SwitchBot "Turn OFF" command (`57 01 02`).
* `scan` — Scans for nearby BLE advertisements for 15 seconds (prints names, MACs, and RSSIs).
* `exit` — Cleanly closes BLE sessions and shuts down the web server.

---

## HTTP REST API

The web server hosts two simple endpoints that accept POST requests.

### 1. Turn On the Switch
* **URL**: `/api/switch/on`
* **Method**: `POST`
* **Response**:
  - `200 OK` on success:
    ```json
    { "message": "Switch turned ON successfully." }
    ```
  - `500 Internal Server Error` on connection/write failure:
    ```json
    { "error": "Failed to communicate with SwitchBot." }
    ```

### 2. Turn Off the Switch
* **URL**: `/api/switch/off`
* **Method**: `POST`
* **Response**:
  - `200 OK` on success:
    ```json
    { "message": "Switch turned OFF successfully." }
    ```
  - `500 Internal Server Error` on failure.

#### Example Curl Command
```bash
curl -X POST http://localhost:5000/api/switch/on
```

---

## iOS Shortcuts Integration

You can easily trigger the SwitchBot Bot from an iPhone or iPad:
1. Open the **Shortcuts** app on iOS.
2. Add a new action: **Get Contents of URL**.
3. Set the URL to your host PC's IP and port, e.g., `http://<your-pc-ip>:5000/api/switch/on`.
4. Set the Method to **POST**.
5. Save the shortcut. Now you can control your SwitchBot using Siri, widgets, or automation rules.
