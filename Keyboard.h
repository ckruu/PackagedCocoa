// Created by DeviceIoControl

#pragma once

#include "IKeyboard.h"
#include "IAnimation.h"
#include "SystemAnimation.h"
#include "IKeyboardCommunicator.h"

class Keyboard
	: public IKeyboard
{
public:
	Keyboard();

	void SetColour(uint8_t r, uint8_t g, uint8_t b, Zone zone) override;
	void SysAnimation(SystemAnimation animation) override;
	void PlayAnimation(IAnimation& animation, bool bShouldLoop = true) override;

	KeyboardType GetKBType() const;

	// Backlight brightness, raw EC level 0 (dark) .. 255 (max).
	bool SetBrightness(uint8_t raw);

	// Master keyboard backlight power switch.
	bool SetEnabled(bool enabled);

	// Reads back the EC brightness byte (Insyde DCHU get export); see
	// IKeyboardCommunicator::TryReadBrightness. Returns false when unsupported.
	bool TryReadBrightness(uint8_t& raw);

	// Diagnostics from the most recent get-export call.
	unsigned long LastGetResult() const;
	uint8_t LastGetFlag() const;

	// Return code of the most recent DCHU set-export write (103 = accepted).
	unsigned long LastWriteResult() const;

	// True when the communicator can reach the hardware (InsydeDCHU.dll loaded,
	// exports resolved) - lets the helper report "writes unavailable" loudly
	// instead of letting every write fail silently.
	bool IsWriteReady() const;

	~Keyboard() = default;

private:
	KeyboardType m_kbType;
	IKeyboardCommunicatorPtr m_ptrKbComms{};

	void Animate(IAnimation& animation);
};