#pragma once

#include "stdafx.h"

// Full stock-CCC block while stashed (CLEV-46).
//
// Layer 1 (IFEO): while a stash record exists, the GUI points the Image File
// Execution Options "Debugger" value of every known stock launcher at
// `KBInsydeColours.exe --stock-blocked`. Windows starts this process instead
// of the stock exe; RunBlockedLaunch logs the attempt and exits immediately,
// so the stock process never runs.
//
// Layer 2 (watchdog): active ONLY while %LOCALAPPDATA%\ClevoKb\oem-stash.json
// exists. Polls every 250 ms and terminates any process whose image path is
// under the stock Clevo stack directories (WindowsApps\CLEVOCO.* and
// Program Files (x86)\ControlCenter\), except PackagedCocoa.exe,
// KBInsydeColours.exe and GpuWorker.exe. This catches anything the IFEO list
// missed (generic exe names, protocol activation, Start tile, scripts, new
// package versions). State is mirrored to oem-block.ini for the GUI status.
namespace StockBlock
{
	// IFEO Debugger target: logs the blocked launch attempt to hardware.log
	// and returns immediately (never touches hardware, never creates a mutex).
	int RunBlockedLaunch(int argc, const wchar_t* argv[]);

	void Start();
	void Tick();
	void Stop();
}
