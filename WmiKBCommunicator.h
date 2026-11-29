// Created by DeviceIoControl

#pragma once

#include "stdafx.h"
#include "WbemService.h"
#include "ScopedComPtr.h"
#include "IKeyboardCommunicator.h"

#define CLEVO_WMI_OBJECT_NAME L"CLEVO_GET"
#define CLEVO_WMI_KB_FUNCTION_NAME L"SetKBLED"
#define CLEVO_WMI_INSTANCE_NAME L"CLEVO_GET.InstanceName='ACPI\\PNP0C14\\0_0'"

class WmiKBCommunicator
	: public IKeyboardCommunicator
{
public:
	WmiKBCommunicator()
	{
		// The factory constructs every communicator up front, so tolerate machines
		// where the CLEVO_GET WMI class is missing instead of dereferencing null.
		m_pClevoGetObject = WMI::Get()->GetWbemClassObject(CLEVO_WMI_OBJECT_NAME);

		IWbemClassObject* pDataParameter = nullptr;
		if (m_pClevoGetObject.IsValid())
		{
			m_pClevoGetObject->GetMethod(CLEVO_WMI_KB_FUNCTION_NAME, NULL, &pDataParameter, nullptr);
		}

		m_pDataParameter.Reset(pDataParameter);
	}

	bool SetKeyboardColour(Zone zone, const Colour& colour) override 
	{
		if (zone == Zone::ALL)
		{
			for (int i = 0; i < 3; ++i)
			{
				const std::array<uint8_t, 4> parameterData
				{ 
					colour[INDEX_COLOUR_GREEN],
					colour[INDEX_COLOUR_RED],
					colour[INDEX_COLOUR_BLUE],
					0xF0 + i
				};

				this->SendKeyboardData(*reinterpret_cast<const uint32_t*>(parameterData.data()));
			}

			return true;
		}
		else
		{
			const std::array<uint8_t, 4> parameterData
			{
				colour[INDEX_COLOUR_GREEN],
				colour[INDEX_COLOUR_RED],
				colour[INDEX_COLOUR_BLUE],
				0xF0 + static_cast<uint16_t>(zone)
			};

			return this->SendKeyboardData(*reinterpret_cast<const uint32_t*>(parameterData.data()));
		}

		return false;
	}

	bool SendKeyboardData(uint32_t data) override
	{
		if (!m_pClevoGetObject.IsValid() || !m_pDataParameter.IsValid())
		{
			return false;
		}

		VARIANT parameters = { 0 };
		parameters.vt = VT_I4;
		parameters.uintVal = data;

		const auto hr = m_pDataParameter->Put((BSTR)L"Data", NULL, &parameters, CIM_UINT32);
		std::ignore = WMI::Get()->ExecuteMethod(CLEVO_WMI_INSTANCE_NAME, CLEVO_WMI_KB_FUNCTION_NAME, m_pDataParameter.Get());

		return SUCCEEDED(hr);
	}

	bool SetBrightness(uint8_t raw) override
	{
		return this->SendKeyboardData(0xF4000000 | raw);
	}

	bool SetEnabled(bool enabled) override
	{
		return this->SendKeyboardData(enabled ? 0xE007F001 : 0xE0003001);
	}

	~WmiKBCommunicator() = default;

private:
	ScopedComPtr<IWbemClassObject> m_pDataParameter;
	ScopedComPtr<IWbemClassObject> m_pClevoGetObject;
};