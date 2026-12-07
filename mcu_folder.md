# MCU Folder (Mackie Control)

The **MCU** folder turns Macro Deck into a **Mackie Control** surface. It has eight channel strips with the DAW's track names, REC / SOLO / MUTE / SELECT keys, faders, bank, channel and transport keys.

The MCU uses its own MIDI port, **`MIDI Router MCU`**. Your DAW sees it as a Mackie Control unit and controls it with its own Mackie Control support, so there is nothing to map or export. Track names, button lights and fader positions come from the DAW.

The MCU works alongside the [Virtual MIDI Device](virtual_midi_device.md). Both can be on at the same time.

## Using the MCU Folder

Create a folder on your Macro Deck and set its view to **MCU**.

- **Power key** : turns the MCU on or off.
- **BANK ◀ / ▶:** move  strips to the previous or next tracks.
- **CH ◀ / ▶:** move the strips by one track.
- **Stop, Play, Record:** the DAW's transport.
- **Display:** two lines per strip, each up to 7 characters, as the DAW sends them. 
- **REC, SOLO, MUTE, SEL:** record-arm, solo, mute and select keys.
- **Faders 1–8:** volume faders.

### On (Green LED)

- The `MIDI Router MCU` port is created and available to your DAW. 
- **Keys:** Send Note On when pressed and Note Off when released

### Off (Red LED)

- The `MIDI Router MCU` port is removed.

The MCU starts **off** each time Macro Deck starts. Turn it on with the power key in the folder. 

## Setting Up Your DAW

1. **Turn on the MCU** with the power key in the MCU folder.
2. **Add a Mackie Control surface** in your DAW and choose **`MIDI Router MCU`** as both its **Input** and **Output**:

| DAW | Where |
|---|---|
| Cubase / Nuendo | **15:** **Studio → Studio Setup**, click **+**, add **Mackie Control** <br> **16:** **Settings → External Devices**, click **+**, select **Mackie → Control**  |
| Ableton Live | **Settings → Tempo & MIDI**, **Control Surface:** `MackieControl` |
| Logic Pro | **Control Surfaces → Setup**, **New → Install → Mackie Control** |

3. In your DAW's general MIDI input settings, don't use `MIDI Router MCU` as an instrument input. Otherwise the fader and key messages can also go to tracks.

### MIDI Ports

The port is created the same way as the Virtual Device's:

- **macOS:** CoreMIDI
- **Windows:** [Windows MIDI Services](https://github.com/microsoft/MIDI/releases)

**Important:**
- Windows MIDI Services ([Transport package](https://github.com/microsoft/MIDI/releases)) must be installed to turn on the MCU on Windows.

