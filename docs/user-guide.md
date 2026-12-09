# Using TAKT

Configure physical outputs in the desktop app. Configure which effects feed those outputs on the **TAKT** page inside SimHub. The device and channel **Test** buttons in the desktop app work independently of game telemetry.

## Choose an interface

Open **Output devices**, enable the interface connected to your transducer amplifier, and check its state. **Refresh** rescans connected devices. Keep the amplifier low while identifying outputs, then use **Test** to play a short tone.

![Output devices workspace showing interface selection, requested and actual buffers, Test buttons and Windows volume hold](images/output-devices.png)

*The device list before enabling an output. The first row is a preview device; available hardware varies by computer. An inactive device shows “Actual: not opened”.*

| Control or readout | How to use it |
| --- | --- |
| WASAPI exclusive | Select a dedicated Windows playback endpoint. While TAKT owns it exclusively, other programs cannot play through it. Selecting your default speakers can silence normal system audio. |
| Requested / actual buffer | The requested time is a preference. Read the actual driver buffer after the stream opens. If playback breaks up, try a larger request. A driver may negotiate a different buffer. |
| Windows volume / hold | On an eligible non-default endpoint, hold can restore the Windows master level to 100% if opening the stream causes a volume drop. Later manual changes remain under your control. Set the physical amplifier gain appropriately. |
| ASIO devices | Enable this experimental option in Settings if the Windows endpoint hides channels your vendor's driver exposes. Choose the driver in Output devices. Set its buffer in the driver's control panel. ASIO has no Windows endpoint volume control. |

Avoid enabling two routes to the same hardware while identifying a problem. The driver determines available channels, formats and buffer sizes. **Actual buffer** is stream timing. End-to-end latency also depends on the game, SimHub, the driver and hardware.

## Map and balance physical channels

1. In **Channels & dynamics**, test each output separately. A label such as `A.1` identifies the device and physical channel. Give it a descriptive name such as *Seat left*.
2. Start at unity channel gain (100%). Set 0% to mute a channel or use the trim up to 200% to balance different positions. Click **Save** to persist your configuration.
3. In SimHub's **TAKT** page, open the embedded profile, expand an effect and assign the intended channels. A stock ShakeIt output profile and the TAKT embedded profile have separate output routing.

The bridge reads frequency and gain from ShakeIt renderers implementing `IToneRenderer`. Other renderer types are skipped. The parametric engine effect is unsupported in 1.0.2. The IPC channel map has space for 32 physical channels and a snapshot can hold up to 256 voices.

![Channels & dynamics workspace with channel names and gain controls beside the live mix comparison graph](images/channels-and-dynamics.png)

*Sample channels illustrate the layout. The graph displays the built-in demo signal while idle; playback replaces it with the selected channel's signal.*

## Tune overlapping effects

Start with **6 dB headroom** and an **85% limiter knee**. Headroom attenuates the mixed signal before limiting, giving simultaneous effects more space. The setting spans 0–12 dB. Raising it reduces the level sent onward. The knee sets where soft peak limiting begins, from 70% to 95% of full scale. A lower knee starts compressing peaks earlier. Channel gain also affects how often a channel reaches the knee.

While running a combination of effects you recognize, compare the pre- and post-dynamics traces. If strong effects flatten the combined signal, increase headroom or reduce effect/channel gain. Use **Reset recommended** to restore the two dynamics defaults. The digital limiter cannot detect clipping in an external amplifier.

## Daily operation

**Overview** summarizes engines, channels and recent signal. **Diagnostics** shows output status and provides **Open log folder**. Its optional ten-click benchmark compares the TAKT path (labeled **PULS**) with SimHub native shared-mode output captured through Windows loopback. Select the corresponding target and follow the prompts to click SimHub Test. These software timing measurements exclude mechanical transducer response.

![Overview workspace showing device and channel counts, actual buffer status and recent output](images/overview.png)

*Overview before setup: no active devices or channels, a disconnected plugin and a flat recent-output trace.*

In **Settings**, **Start with SimHub** lets the plugin launch the app, **Close with SimHub** exits once a previously connected plugin stops sending its heartbeat, and **Start minimized** opens TAKT in the notification area. The window's close button sends TAKT to the tray. To release the devices and stop the process, choose **Exit** from the tray icon. [Updates](updates.md) · [Troubleshooting](troubleshooting.md)
