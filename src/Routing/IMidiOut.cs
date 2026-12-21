namespace MIDIRouter.Routing;

internal interface IMidiOut
{
	void SendNoteOn(int channel, int note, int velocity);

	void SendNoteOff(int channel, int note);

	void SendControlChange(int channel, int controller, int value);

	void SendProgramChange(int channel, int program);

	// body: what goes between F0 and F7.
	void SendSysEx(ReadOnlySpan<byte> body);
}
