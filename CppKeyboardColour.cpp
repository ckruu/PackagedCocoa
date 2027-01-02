// Created by DeviceIoControl

#include "stdafx.h"

#include "Test.h"
#include "Keyboard.h"
#include "Animations.h"
#include "ServiceMain.h"
#include "CommandLine.h"
#include "HelperRun.h"
#include "StockBlock.h"

#pragma warning(disable: 4995)

namespace
{
	// Returns the token that follows `flag` on the command line, or nullptr.
	const wchar_t* FindValue(int argc, const wchar_t* argv[], const wchar_t* flag)
	{
		for (int i = 1; i + 1 < argc; ++i)
		{
			if (_wcsicmp(argv[i], flag) == 0)
			{
				return argv[i + 1];
			}
		}

		return nullptr;
	}

	std::vector<Colour> ParsePalette(const wchar_t* value)
	{
		std::vector<Colour> palette{};

		if (!value)
		{
			return palette;
		}

		const std::wstring csv(value);
		size_t start = 0;
		while (start <= csv.size())
		{
			const size_t comma = csv.find(L',', start);
			std::wstring token = csv.substr(start,
				comma == std::wstring::npos ? std::wstring::npos : comma - start);

			token.erase(std::remove_if(token.begin(), token.end(), ::isspace), token.end());

			if (token.size() == 6)
			{
				wchar_t* end = nullptr;
				const unsigned long raw = std::wcstoul(token.c_str(), &end, 16);
				if (end == token.c_str() + token.size())
				{
					Colour colour{};
					colour[INDEX_COLOUR_RED] = static_cast<uint8_t>((raw >> 16) & 0xFF);
					colour[INDEX_COLOUR_GREEN] = static_cast<uint8_t>((raw >> 8) & 0xFF);
					colour[INDEX_COLOUR_BLUE] = static_cast<uint8_t>(raw & 0xFF);
					palette.push_back(colour);
				}
			}

			if (comma == std::wstring::npos)
			{
				break;
			}

			start = comma + 1;
		}

		return palette;
	}

	float ParseSpeed(const wchar_t* value)
	{
		if (!value)
		{
			return 1.0f;
		}

		const float speed = static_cast<float>(_wtof(value));
		if (speed <= 0.0f)
		{
			return 1.0f;
		}

		return std::min(4.0f, std::max(0.25f, speed));
	}

	int PrintUsage()
	{
		std::cout <<
			"Commands:\n"
			"  KeyboardColour.exe setcolor R G B\n"
			"  KeyboardColour.exe theme [breathe|newcolourbreathe|colourtransform|colourshift|blink]\n"
			"      [--colors RRGGBB,RRGGBB,...] [--speed 0.25..4.0]\n"
			"  KeyboardColour.exe brightness 0-255\n"
			"  KeyboardColour.exe run   (background helper; applies %LocalAppData%\\ClevoKb\\state.ini)\n";
		return ERROR_INVALID_PARAMETER;
	}
}

int wmain(int argc, const wchar_t* argv[])
{
	// IFEO "Debugger" target for blocked stock executables (CLEV-46): must be
	// handled before the Keyboard object is constructed so a blocked launch
	// never loads InsydeDCHU.dll or touches hardware — it only logs and exits.
	for (int i = 1; i < argc; ++i)
	{
		if (_wcsicmp(argv[i], L"--stock-blocked") == 0)
		{
			return StockBlock::RunBlockedLaunch(argc, argv);
		}
	}

	Keyboard keyboard;
	const auto cmdLines = CommandLine::GetCommandLines(argc, argv);

	if (CommandLine::Contains(L"run", cmdLines))
	{
		return HelperRun::Main();
	}

	if (CommandLine::Contains(L"setcolor", cmdLines))
	{
		if (argc < 5)
		{
			std::wcout << L"Usage: KeyboardColour.exe setcolor R G B\n";
			return ERROR_INVALID_PARAMETER;
		}

		uint8_t r = static_cast<uint8_t>(_wtoi(argv[2]));
		uint8_t g = static_cast<uint8_t>(_wtoi(argv[3]));
		uint8_t b = static_cast<uint8_t>(_wtoi(argv[4]));

		keyboard.SetColour(r, g, b, Zone::ALL);
		return 0;
	}

	if (CommandLine::Contains(L"brightness", cmdLines))
	{
		if (argc < 3)
		{
			std::wcout << L"Usage: KeyboardColour.exe brightness 0-255\n";
			return ERROR_INVALID_PARAMETER;
		}

		const int raw = std::min(255, std::max(0, _wtoi(argv[2])));
		keyboard.SetBrightness(static_cast<uint8_t>(raw));
		return 0;
	}

	if (CommandLine::Contains(L"hwmode", cmdLines))
	{
		std::cout << "Hardware EC modes were removed - they had no effect on this keyboard.\n";
		return ERROR_INVALID_PARAMETER;
	}

	if (CommandLine::Contains(L"fnsim", cmdLines))
	{
		// DEBUG ONLY: publish a test Fn event through the running helper's pipe
		// (never touches the AcpiBridge device or OutLog). Usage: fnsim <value>
		const wchar_t* arg = FindValue(argc, argv, L"fnsim");
		if (arg == nullptr)
		{
			std::wcout << L"Usage: KBInsydeColours.exe fnsim <value>\n";
			return ERROR_INVALID_PARAMETER;
		}

		wchar_t* end = nullptr;
		const unsigned long value = std::wcstoul(arg, &end, 0);
		if (end == arg || *end != L'\0')
		{
			std::wcout << L"Usage: KBInsydeColours.exe fnsim <value>\n";
			return ERROR_INVALID_PARAMETER;
		}

		return HelperRun::InjectTestEvent(value);
	}

	// Existing theme/animation logic (with optional custom palette and speed).
	std::unique_ptr<IAnimation> pAnimation{};

	if (!CommandLine::Contains(L"theme", cmdLines))
	{
		return PrintUsage();
	}

	const std::vector<Colour> palette = ParsePalette(FindValue(argc, argv, L"--colors"));
	const float speed = ParseSpeed(FindValue(argc, argv, L"--speed"));

	if (CommandLine::Contains(L"breathe", cmdLines))
	{
		pAnimation = std::make_unique<BreatheAnimation>(palette, speed);
	}
	else if (CommandLine::Contains(L"colourshift", cmdLines))
	{
		pAnimation = std::make_unique<ColourShiftAnimation>();
	}
	else if (CommandLine::Contains(L"newcolourbreathe", cmdLines))
	{
		pAnimation = std::make_unique<BreatheAnimationNewColours>(palette, speed);
	}
	else if (CommandLine::Contains(L"colourtransform", cmdLines))
	{
		pAnimation = std::make_unique<ColourTransformAnimation>(palette, speed);
	}
	else if (CommandLine::Contains(L"blink", cmdLines))
	{
		pAnimation = std::make_unique<PulsatingBlinkAnimation>(palette, speed);
	}

	if (pAnimation)
	{
		keyboard.PlayAnimation(*pAnimation, true);
	}
	else
	{
		std::cout << "No animation was provided. Exiting...\n";
	}

	return 0;
}