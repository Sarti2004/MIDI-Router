# Virtual MIDI Device

The **Virtual Device** is a customizable mixer of buttons and sliders in Macro Deck that works like a hardware MIDI controller. It creates its own midi ports and your DAW recognizes these ports just like those of a physical MIDI controller.

You can also export the device to **Cubase / Nuendo** as a MIDI Remote script, preserving its layout and MIDI assignments. This allows you to map controls using Cubase's Mapping Assistant.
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
- Use channel 15, CC 112–119 for QC
