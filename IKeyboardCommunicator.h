// Created by DeviceIoControl

#pragma once

#include "stdafx.h"

#include "Zone.h"
#include "Colour.h"

class IKeyboardCommunicator
{
public:
	virtual bool SendKeyboardData(uint32_t data) = 0;
	virtual bool SetKeyboardColour(Zone zone, const Colour& colour) = 0;

	// Backlight brightness as a raw EC level (0 = dark, 255 = max). Anchored to the
	// legacy Clevo WMI brightness codes where 0x2F/0x5F/0x8F/0xBF were 25/50/75/100%.
	virtual bool SetBrightness(uint8_t raw) { return false; }

	// Master keyboard backlight power switch (keeps the EC out of the LED circuit).
	virtual bool SetEnabled(bool enabled) { return false; }

	// Reads back the EC keyboard-brightness byte through InsydeDCHU's get export
	// (when the DLL ships one). Lets the helper notice device-side brightness
	// changes (built-in Fn shortcuts) that never pass through state.ini, so the
	// GUI can mirror them to the external keyboard while sync is on. Returns
	// false when unsupported; callers calibrate against a known written value
	// before trusting the channel.
	virtual bool TryReadBrightness(uint8_t& raw) { return false; }

	// Diagnostics for the get export (return code / trailing flag byte of the
	// most recent read); zero when unsupported.
	virtual unsigned long LastGetResult() const { return 0; }
	virtual uint8_t LastGetFlag() const { return 0; }

	// Return code of the most recent write through the DCHU set export (0 when
	// unsupported). Stock DCHU(103, ...) writes return 103 on success, so
	// callers use this as the EC-side ack for a brightness write.
	virtual unsigned long LastWriteResult() const { return 0; }

	// True when this communicator can actually deliver writes (fake: always,
	// Insyde: only with InsydeDCHU.dll loaded and both exports resolved).
	virtual bool IsReady() const { return true; }

	virtual ~IKeyboardCommunicator() = default;
};

using IKeyboardCommunicatorPtr = std::shared_ptr<IKeyboardCommunicator>;