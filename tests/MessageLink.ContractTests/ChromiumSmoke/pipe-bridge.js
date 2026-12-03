// Windows only, for ChromiumSmoke: starts the browser named first with the arguments after it, and moves this script's standard input and output
// onto the browser's descriptors 3 and 4, where --remote-debugging-pipe reads and writes. The Linux launcher does the same with /bin/sh.
// The browser's own output is discarded. Ends when the browser ends; closing this script's input closes the browser's pipe.
const { spawn } = require('child_process');
const [browser, ...args] = process.argv.slice(2);
const child = spawn(browser, args, { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'], windowsHide: true });
process.stdin.pipe(child.stdio[3]);
child.stdio[4].pipe(process.stdout);
child.on('exit', code => process.exit(code ?? 1));
child.on('error', () => process.exit(2));
