// Created by DeviceIoControl

#include "stdafx.h"
#include "Keyboard.h"
#include "DeviceIdRetriever.h"
#include "DeviceIdTranslator.h"
#include "KeyboardCommunicatorFactory.h"

Keyboard::Keyboard()
{
	DeviceIdRetriever devIdRetriever{};
	DeviceIdTranslator devIdTranslator{};
	KeyboardCommunicatorFactory kbCommFactory{};

	const auto deviceId = devIdRetriever.GetDeviceID();

	m_kbType = devIdTranslator.TranslateToKBType(deviceId);
	m_ptrKbComms = kbCommFactory.Create(deviceId);
}

void Keyboard::SetColour(uint8_t r, uint8_t g, uint8_t b, Zone zone)
{
	Colour colour{};

	colour[INDEX_COLOUR_RED] = r;
	colour[INDEX_COLOUR_GREEN] = g;
	colour[INDEX_COLOUR_BLUE] = b;

	m_ptrKbComms->SetKeyboardColour(zone, colour);
}

KeyboardType Keyboard::GetKBType() const
{
	return m_kbType;
};

void Keyboard::SysAnimation(SystemAnimation animation)
{
	switch (animation)
	{
	case SystemAnimation::KB_MODE_OFF:
		return this->SetColour(0x00, 0x00, 0x00, Zone::ALL);

	case SystemAnimation::KB_MODE_STANDARD:
		return this->SetColour(0x00, 0x00, 0xFF, Zone::ALL);
	}

	m_ptrKbComms->SendKeyboardData(static_cast<uint32_t>(animation));
}

bool Keyboard::SetBrightness(uint8_t raw)
{
	return m_ptrKbComms->SetBrightness(raw);
}

bool Keyboard::SetEnabled(bool enabled)
{
	return m_ptrKbComms->SetEnabled(enabled);
}

bool Keyboard::TryReadBrightness(uint8_t& raw)
{
	return m_ptrKbComms && m_ptrKbComms->TryReadBrightness(raw);
}

unsigned long Keyboard::LastGetResult() const
{
	return m_ptrKbComms ? m_ptrKbComms->LastGetResult() : 0;
}

uint8_t Keyboard::LastGetFlag() const
{
	return m_ptrKbComms ? m_ptrKbComms->LastGetFlag() : 0;
}

unsigned long Keyboard::LastWriteResult() const
{
	return m_ptrKbComms ? m_ptrKbComms->LastWriteResult() : 0;
}

bool Keyboard::IsWriteReady() const
{
	return m_ptrKbComms && m_ptrKbComms->IsReady();
}

void Keyboard::Animate(IAnimation& animation)
{
	for (size_t i = 0; i < animation.Size(); ++i)
	{
		if (const auto frame = animation.GetFrame(i))
		{
			this->SetColour(
				frame->colour[INDEX_COLOUR_RED],
				frame->colour[INDEX_COLOUR_GREEN],
				frame->colour[INDEX_COLOUR_BLUE],
				frame->zone
			);

			Sleep(frame->ms_time);
		}
	}
}

void Keyboard::PlayAnimation(IAnimation& animation, bool bShouldLoop /*= true*/)
{
	if (animation.IsSupportedKB(this->GetKBType()))
	{
		do
		{
			this->Animate(animation);

		} while (bShouldLoop);
	}
}