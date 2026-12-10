using InkAndEcho.Cli;
using MetatronGameKit.Terminal;

// UTF-8 output, pinned before one character is written: the HUD's panel border is Unicode box drawing whenever
// colour is on, and a redirected stdout on Windows would otherwise turn it into mojibake (ConsoleOutput says why).
ConsoleOutput.PinUtf8();

// The consumer owns Main (Metatron ADR-0001): argv in, exit code out. All logic - verb dispatch, the
// top-level exception boundary, the elegant-error translation - lives in InkAndEchoCli.
return await InkAndEchoCli.Run(args);
