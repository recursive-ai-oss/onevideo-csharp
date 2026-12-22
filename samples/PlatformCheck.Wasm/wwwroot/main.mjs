import { dotnet } from './_framework/dotnet.js';

const { runMain } = await dotnet.withDiagnosticTracing(false).create();
process.exit(await runMain());
