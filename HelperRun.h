#pragma once

#include "stdafx.h"

namespace HelperRun
{
	// Background daemon mode: owns the animation loop so effects keep playing
	// without the GUI. Reads %LocalAppData%\ClevoKb\state.ini, applies changes
	// as they appear, re-applies after sleep/resume, exits on Command=exit.
	int Main();

	// DEBUG ONLY (fnsim test command): hands a test Fn event value to the
	// running helper through fn-sim.ini. Never touches the AcpiBridge device or
	// OutLog and never uses hardware-cmd.ini.
	int InjectTestEvent(unsigned long value);
}