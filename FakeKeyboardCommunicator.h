#pragma once

#include "stdafx.h"
#include <iomanip>
#include "IKeyboardCommunicator.h"

class FakeKeyboardCommunicator
	: public IKeyboardCommunicator
{
public:
	FakeKeyboardCommunicator() = default;

	bool SendKeyboardData(uint32_t data) override
	{
		std::cout << "Data: 0x" << std::hex << data << std::dec << "\n";
		return true;
	}

	bool SetKeyboardColour(Zone zone, const Colour& colour) override
	{
		std::cout << "Zone: 0x" << std::hex << static_cast<int>(zone) << std::dec << ", Colour: "
			<< "(RED - " << static_cast<int>(colour[INDEX_COLOUR_RED]) << "), "
			<< "(GREEN - " << static_cast<int>(colour[INDEX_COLOUR_GREEN]) << "), "
			<< "(BLUE - " << static_cast<int>(colour[INDEX_COLOUR_BLUE]) << ") \n\n";

		return true;
	}

	bool SetBrightness(uint8_t raw) override
	{
		std::cout << "Brightness: " << static_cast<int>(raw) << "\n";
		return true;
	}

	bool SetEnabled(bool enabled) override
	{
		std::cout << "Keyboard: " << (enabled ? "enabled" : "disabled") << "\n";
		return true;
	}

	~FakeKeyboardCommunicator() override = default;
};