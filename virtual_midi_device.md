# Virtual MIDI Device

The **Virtual Device** is a customizable mixer of buttons and sliders in Macro Deck that works like a hardware MIDI controller. It creates its own midi ports and your DAW recognizes these ports just like those of a physical MIDI controller.

You can also export the device to **Cubase / Nuendo** as a MIDI Remote script, preserving its layout and MIDI assignments. This allows you to map controls using Cubase's Mapping Assistant. 
It can also be exported to **Ableton Live** as a Remote Script, which adds the selected device's parameters and track and device names; map the other controls with Live's MIDI Map Mode.
For **Camelot** (Audio Modeling), it exports a Remote Control profile: controls labelled after a Camelot action drive that action.
For **VirtualDJ**, it exports a controller definition, so its controls show up by name in VirtualDJ's Controllers settings.
<img width="1493" height="968" alt="Screenshot 2026-11-18 at 14 53 09" src="https://github.com/user-attachments/assets/f8d90918-dd44-431e-b781-a829790eaaad" />

## Creating a Virtual Device

Open the **Virtual Device** tab on the **MIDI Router** page in Macro Deck.

1. **Choose an element:**
   - **Button**
   - **Small button** (half a cell; two per cell)
   - **Vertical slider**
   - **Horizontal slider**
   - **XY pad**
2. **Place or move elements:**
   - Click an empty cell to place the selected element type.
   - Click an existing element to select it.
   - Click **Move**, then select the destination cell.
3. **Configure the element:**
   - Set its label, color, and size.
   - Choose an action: **Send MIDI note**, **Send MIDI CC**, or **Send program change**.
   - Configure the action's MIDI settings.
   - Sliders send MIDI CC messages based on their position. Enable **Centered (pan)** to use a slider as a pan control.
   - XY pads send one CC for X and one for Y. Options:
     - **Touch:** a touch CC, 127 while touched and 0 on release.
     - **14-bit:** X and Y use CC 1–31 (not 6), with the fine value on CC + 32.
     - **Return to center:** X and Y go back to the center on release.
     
     **Send X**, **Send Y** and **Send touch** send one message, for your app's MIDI learn.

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

2. In Cubase / Nuendo, open the **MIDI Remote** tab and click **Reload Scripts**.

   Cubase automatically detects the device through its MIDI ports and sends control values back to Macro Deck, keeping buttons and sliders synchronized.

3. **Map your controls** using the Mapping Assistant.

4. **Configure mapping options:**
   - **Faders:** Set Takeover Mode to **Jump**. This allows the Macro Deck sliders to reflect changes made in Cubase.
   - **On/off buttons** (Mute, Solo, Record, etc.): Enable **Toggle**. Otherwise, the function remains active only while the button is held.

**Notes:** 
- Export the script again whenever you modify the Virtual Device layout or MIDI assignments.
- An XY pad's touch CC is a separate button, "<label> Touch".
- Use `midi_router_track_name` and `midi_router_plugin_name` variables to track selected track's name and the name of the plugin 
- Use channel 16, CC 112–119 for QC 

## Exporting to Ableton Live

1. Click **Export to Ableton Live** on the Virtual Device tab, or use the **Export to Ableton Live** action.

   The script is saved to your User Library:

   `<User Library>/Remote Scripts/MIDIRouter_<device name>/`

   The User Library is `Documents/Ableton/User Library` on Windows and `Music/Ableton/User Library` on macOS. If it isn't there, the script is saved to `Documents/MIDI Router/Ableton export` (Windows) or `~/Library/Application Support/MIDI Router/Ableton export` (macOS). Copy the `MIDIRouter_…` folder into your User Library's `Remote Scripts` folder.

2. **Restart Live.**

3. In **Settings -> Tempo & MIDI**:
   - **Control Surface:** choose `MIDIRouter_<device name>`, with the device's port as **Input** and **Output**.
   - In the MIDI Ports list, turn on **Remote** for the device's input and output. This lets MIDI-mapped controls (mute, solo, faders) send their state back to Macro Deck.

4. **Map your controls** with Live's MIDI Map Mode (Ctrl+M / Cmd+M).

**Notes:**
- Channel 16, CC 112–119 control the first 8 parameters of the selected device (a rack's macros, or a plugin's configured parameters), without any mapping. On a track where no device has been clicked yet, that is the track's first device. Don't MIDI-map these CCs yourself.
- In Live's MIDI settings, leave the `Router: <device name>` ports unchecked: they are MIDI Router's side of the device. 
- `midi_router_track_name` and `midi_router_plugin_name` show the selected track and the selected device.
- The script only depends on the device's name: export again (and restart Live) only after renaming the Virtual Device.

## Exporting to Camelot

Camelot's Global Remote Control has a fixed list of actions (next song, panic, play, levels…). The export assigns them by the controls' labels.

1. **Label the controls** after Camelot actions:
   - **Buttons:** Next Song, Previous Song, Next Scene, Previous Scene, Next View, Previous View, Page Up, Page Down, Advance, Reverse, Panic, Tap Tempo, Stop, Next Marker, Previous Marker, Next Scene Marker, Previous Scene Marker, Next Event, Previous Event, Go To Marker 1–15 (or Marker 1–15), Transpose Up, Transpose Down.
   - **On/off buttons** (each press toggles): Play, Main Out Mute, Mute Song Layers, Mute Backing Tracks, Scene Layer 1–16 Mute, Song Rack 1–16 Mute, Setlist Rack 1–16 Mute, Backing Track 1–16 Mute.
   - **Faders and knobs:** Main Out Level, Song Level, Scene Level, Backing Tracks Level, Metronome Level, Master Compressor, Master EQ Low / Mid / High, Master Delay, Master Reverb, Scene Layer 1–16 Level, Song Rack 1–16 Level, Setlist Rack 1–16 Level, Backing Track 1–16 Level.

   Controls with other labels, XY pads, and buttons sending a program change, are left out: map them inside Camelot songs with MIDI Learn as usual. 

2. Click **Export to Camelot** on the Virtual Device tab, or use the **Export to Camelot** action.

   The profile is saved as `MIDIRouter_<device name>.xml` to Camelot's `InputControllers/User` folder (`~/Library/Audio Modeling/Camelot` on macOS, `%APPDATA%\Audio Modeling\Camelot` on Windows). 

3. **Restart Camelot** and select the device's profile on the **Remote Control** page. It listens on the device's port.

**Notes:**
- Export again after changing labels or MIDI assignments. Changes made to the profile in Camelot are overwritten by the next export.

## Exporting to VirtualDJ

1. Click **Export to VirtualDJ** on the Virtual Device tab, or use the **Export to VirtualDJ** action.

   The definition is saved as `MIDIRouter_<device name>.xml` to the `Devices` folder of VirtualDJ's home folder: `~/Library/Application Support/VirtualDJ` 

2. **Restart VirtualDJ.** It recognizes the device by its MIDI port.

3. In **Settings → Controllers**, select the device and **map your controls** using Key field: select a control, then type its action (e.g. `play_pause`, `volume`). Each control is a key named after its label, e.g. a button labelled "Play" is `PLAY`.

**Notes:**
- Your mapping is stored by VirtualDJ and survives exporting again and renaming the device. Renaming a control changes its key, so map that control again.
- Buttons sending a program change aren't exported.
- An XY pad is two sliders, `<LABEL>_X` and `<LABEL>_Y` (14-bit when the pad is), and a `<LABEL>_TOUCH` button.
