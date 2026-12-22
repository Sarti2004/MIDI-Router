<a href="https://macro-deck.app/store/com.sarti2004.midi-router"><img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png" align="right" height="56"></a>

# MIDI Router 

A Macro Deck 3 plugin that routes input from MIDI keyboards and controllers to music apps (Dorico, DAWs, etc.), while allowing Macro Deck triggers to intercept specific MIDI messages.

**Only subscribed keys and controllers are intercepted in Control mode. Everything else passes through unchanged, with almost no added latency.** With no subscriptions, MIDI Router works as a simple MIDI Thru.

Built mainly for [DoriDeck](https://github.com/Sarti2004/DoriDeck), but can be used as a standalone MD controller and any other MD plugin can subscribe.

**Also included:** a [Virtual MIDI Device](https://github.com/Sarti2004/MIDI-Router/blob/main/virtual_midi_device.md), a controller of buttons and faders in Macro Deck that you map in any music app, with values sent back. One-click setup for Cubase, Ableton Live, VirtualDJ.

```
keyboard ──► MIDI Router ──► virtual / loopback port ──► App(Dorico, etc.)
                  │
                  └── subscribed events ──► Macro Deck triggers, other plugins
```
```
Virtual Midi Device ◄──► virtual ports(IN, OUT) ◄──► App(DAW, etc.)
```
## Setup

### 1. Create a MIDI output port (only on Windows without Windows MIDI Services)

On macOS and Linux, MIDI Router creates its own virtual MIDI port automatically.

On Windows with Windows MIDI Services, MIDI Router does the same: it creates a basic loopback port
while it runs and removes it when it stops.

On older Windows, create a loopback MIDI port once using either:

- [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html)
- Windows MIDI Services (loopback endpoint)

### 2. Configure your music application (once)

In your music application, disable hardware MIDI keyboard.

**For Dorico:**

1. Open **Preferences → Play → MIDI Input Devices**.
2. Uncheck your hardware keyboard.

### 3. Configure the plugin

Open the plugin settings in Macro Deck:

- **Keyboards:** Select the MIDI keyboards and controllers you want to route.
- **Output port:** Select the router's virtual port, or your loopback port on Windows without Windows MIDI Services.
- **Mode shortcuts (optional):** Configure keyboard keys to switch between Play and Control modes. See [Modes](#modes).

## Using MIDI Router with Macro Deck

### MIDI triggers (events)

Assign MD actions to specific MIDI notes or controllers (CCs). Use it with action buttons or automations.

In the Macro Deck **Events** block, select:

| Setting | Value |
|---|---|
| Provider | MIDI Router |
| Event | MIDI key pressed, MIDI key released, or MIDI controller (CC) |
| MIDI device | The keyboard or controller to listen to |
| Key / Controller | The MIDI note or CC number |

Attach the MD actions you want to execute when the event occurs.

**Note:** Only subscribed events are intercepted, and only in Control mode.


### Modes

The Router has two modes:

**Play (default)** — Use your keyboard normally. MIDI passes through to the app without triggering actions. "Switch the mode" shortcuts are the only exception.

**Control** — Subscribed notes and CCs trigger their assigned actions instead of reaching the app. Everything else still goes to the app.

#### Switching modes

**From Macro Deck**

Use the **MIDI Router mode** action and select *Play*, *Control* or *Toggle* (switches between the two on each press).

The button lights up when its assigned mode is active; a *Toggle* button lights up in Control mode.

**From a keyboard**

Open the **Mode shortcuts (optional)** page in the plugin settings.

Each selected keyboard can have its own shortcut, allowing different keyboards to use different keys or controllers.

Choose a shortcut type:

- **None:** No shortcut.
- **A key:** Use a MIDI note (default: A0).
- **A pedal or controller (CC):** Use a controller number (default: CC 67, soft pedal). 

Then choose its behavior:

| Behavior | Description |
|---|---|
| Toggle Play / Control | Switch between modes on each press |
| Control while held | Stay in Control mode while the key or pedal is held |
| Switch to Play | Activate Play mode |
| Switch to Control | Activate Control mode |

The router handles shortcut keys itself, in both modes. They never reach the app, Macro Deck or other plugins.

### Turning MIDI routing on or off

The **MIDI routing on/off** action releases the keyboards (closes them) so another app can use them directly.

This is particularly useful on Windows, where many MIDI drivers allow only one application to access a device at a time.

### Basic Actions
- Send MIDI note
- Send MIDI CC
- Send MIDI Program Change
- Send MIDI SysEx
- MIDI panic
- Learn MIDI code
- Export to Cubase
- Export to Ableton Live
- Export to Camelot
- Export to VirtualDJ
- Virtual MIDI Device on/off

## Virtual Device

The Virtual Device is a customizable mixer of buttons and sliders in Macro Deck that works like a hardware MIDI controller. It creates its own midi ports and your DAW recognizes these ports just like those of a physical MIDI controller. It supports buttons, dials, sliders, and XY pad.

You can also export your Virtual Device as a MIDI controller mapping for the following applications:
- Cubase / Nuendo (MIDI Remote)
- Ableton Live
- Audio Modeling Camelot
- VirtualDJ

### DAW feedback variables

Use these variables to show the values your DAW sends back to the Virtual Device's port, e.g. for button lights or to keep sliders in sync:

| Variable | Value |
|---|---|
| `midi_router_daw_note_<channel>_<note>` | Last velocity the DAW sent for this note |
| `midi_router_daw_cc_<channel>_<cc>` | Last value of this CC |
| `midi_router_daw_program_<channel>` | Last program number |

Channels are 1–16, note and CC numbers 0–127. For example, `midi_router_daw_cc_1_7` is CC 7 on channel 1.

[More details and configuration](https://github.com/Sarti2004/MIDI-Router/blob/main/virtual_midi_device.md)

[Demo](https://www.youtube.com/watch?v=PphNqz_r4Is)

## MCU (Mackie Control)

The **MCU** folder turns Macro Deck into a **Mackie Control** surface.

<img width="1000" alt="Screenshot 2026-12-05 184138" src="https://github.com/user-attachments/assets/523eb7e8-1e55-44be-9a12-0d68c5916f03" />

[More details and configuration](https://github.com/Sarti2004/MIDI-Router/blob/main/mcu_folder.md)

## Subscription API for other plugins

See [API documentation](API.md).

## Known Limitations

- **MIDI Router must be running to forward MIDI.** If your music app receives MIDI from the router instead of the hardware keyboard, the keyboard will be silent when Macro Deck or MIDI Router is not running. Re-enable the hardware keyboard in your music application when using it without the router.

- **Older Windows requires a loopback MIDI port.** MIDI Router creates its own port only through Windows MIDI Services. Without it, create one using [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html).

- **Linux needs the ALSA sequencer.** MIDI Router talks to `libasound.so.2` (alsa-lib) and `/dev/snd/seq`, which esktop distributions have by default; PipeWire and JACK apps see its ports through their ALSA MIDI bridge. Ports are listed by their ALSA port names (`aconnect -l`).

- **Some Windows MIDI devices are single-client.** When MIDI Router has a keyboard open, another application may be unable to access it directly, and vice versa. MIDI Router reports this as *in use by another app* and automatically retries the connection.

## Credits

- [DryWetMIDI](https://github.com/melanchall/drywetmidi) — MIDI communication library (MIT).

## License

MIT License. See [LICENSE](LICENSE).
