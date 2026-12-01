# Virtual MIDI Device

The **Virtual Device** is a customizable mixer of buttons and sliders in Macro Deck that works like a hardware MIDI controller. It creates its own midi ports and your DAW recognizes these ports just like those of a physical MIDI controller.

You can also export the device to **Cubase / Nuendo** as a MIDI Remote script, preserving its layout and MIDI assignments. This allows you to map controls using Cubase's Mapping Assistant. 
It can also be exported to **Ableton Live** as a Remote Script, which adds the selected device's parameters and track and device names; map the other controls with Live's MIDI Map Mode.
<img width="1493" height="968" alt="Screenshot 2026-11-18 at 14 53 09" src="https://github.com/user-attachments/assets/f8d90918-dd44-431e-b781-a829790eaaad" />

## Creating a Virtual Device

Open the **Virtual Device** tab on the **MIDI Router** page in Macro Deck.

1. **Choose an element:**
   - **Button**
   - **Small button** (half a cell; two per cell)
   - **Vertical slider**
   - **Horizontal slider**
2. **Place or move elements:**
   - Click an empty cell to place the selected element type.
   - Click an existing element to select it.
   - Click **Move**, then select the destination cell.
3. **Configure the element:**
   - Set its label, color, and size.
   - Choose an action: **Send MIDI note**, **Send MIDI CC**, or **Send program change**.
   - Configure the action's MIDI settings.
   - Sliders send MIDI CC messages based on their position. Enable **Centered (pan)** to use a slider as a pan control.

All changes are saved automatically.

## Using the Virtual Device

Create a folder on your Macro Deck and set its view to **Virtual MIDI Device**.

Use the power button in the top-right corner to turn the mixer on or off.

### On (Green LED)

- Virtual MIDI ports are created and available to your DAW.
- **Note buttons:** Send Note On when pressed and Note Off when released.
- **CC buttons:** Send their configured CC value when pressed and 0 when released.
- **Sliders:** Send CC values as they move. They use pickup behavior, responding from their current position instead of jumping immediately to the touch position.
- **MIDI feedback:** The mixer listens on its input port to reflect changes made in your DAW.

### Off (Red LED)

- Virtual MIDI ports are removed.
- Controls are dimmed and do not respond.

The device remembers its power state across Macro Deck restarts.

### MIDI Ports

Virtual MIDI ports are created using:

- **macOS:** CoreMIDI
- **Windows:** [Windows MIDI Services](https://github.com/microsoft/MIDI/releases)

Each device uses a loopback MIDI port pair:

- **Device name:** The port opened by your DAW.
- **`Router:` prefix:** The port used internally by the MIDI Router plugin.

**Important:**
- Windows MIDI Services ([Transport package](https://github.com/microsoft/MIDI/releases)) must be installed to turn on the Virtual Device on Windows.
- The Virtual Device name must be different from the MIDI Router's own virtual port name.

## Exporting to Cubase / Nuendo

1. Click **Export to Cubase** on the Virtual Device tab, or use the **Export to Cubase** action.

   The script is saved to:

   `Documents/Steinberg/<Cubase or Nuendo>/MIDI Remote/Driver Scripts/Local/MIDIRouter/virtual-device/`

   On macOS, Macro Deck requests access to the Documents folder on first export.

2. **Turn on the Virtual Device.**

   In Cubase / Nuendo, open the **MIDI Remote** tab and click **Reload Scripts**.

   Cubase automatically detects the device through its MIDI ports and sends control values back to Macro Deck, keeping buttons and sliders synchronized.

3. **Map your controls** using the Mapping Assistant.

4. **Configure mapping options:**
   - **Faders:** Set Takeover Mode to **Jump**. This allows the Macro Deck sliders to reflect changes made in Cubase.
   - **On/off buttons** (Mute, Solo, Record, etc.): Enable **Toggle**. Otherwise, the function remains active only while the button is held.

**Notes:** 
- Export the script again whenever you modify the Virtual Device layout or MIDI assignments.
- Use `midi_router_track_name` and `midi_router_plugin_name` variables to track selected track's name and the name of the plugin 
- Use channel 16, CC 112–119 for QC 

## Exporting to Ableton Live

1. Click **Export to Ableton Live** on the Virtual Device tab, or use the **Export to Ableton Live** action.

   The script is saved to your User Library:

   `<User Library>/Remote Scripts/MIDIRouter_<device name>/`

   The User Library is `Documents/Ableton/User Library` on Windows and `Music/Ableton/User Library` on macOS. If it isn't there, the script is saved to `Documents/MIDI Router/Ableton export` (Windows) or `~/Library/Application Support/MIDI Router/Ableton export` (macOS). Copy the `MIDIRouter_…` folder into your User Library's `Remote Scripts` folder.

2. **Turn on the Virtual Device.** and restart Live.

3. In **Settings -> Tempo & MIDI**:
   - **Control Surface:** choose `MIDIRouter_<device name>`, with the device's port as **Input** and **Output**.
   - In the MIDI Ports list, turn on **Remote** for the device's input and output. This lets MIDI-mapped controls (mute, solo, faders) send their state back to Macro Deck.

4. **Map your controls** with Live's MIDI Map Mode (Ctrl+M / Cmd+M).

**Notes:**
- Channel 16, CC 112–119 control the first 8 parameters of the selected device (a rack's macros, or a plugin's configured parameters), without any mapping. On a track where no device has been clicked yet, that is the track's first device. Don't MIDI-map these CCs yourself.
- In Live's MIDI settings, leave the `Router: <device name>` ports unchecked: they are MIDI Router's side of the device. 
- `midi_router_track_name` and `midi_router_plugin_name` show the selected track and the selected device.
- The script only depends on the device's name: export again (and restart Live) only after renaming the Virtual Device.
