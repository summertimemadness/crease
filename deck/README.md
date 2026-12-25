# Linux components for the broadcast preview

These components are separate from the standalone Crease manager. They cannot build the complete Extra Cover desktop application. The desktop, camera builder, runtime director, simulator, and commercial game assets are excluded.

* `source/engine` contains the Linux port of the GPL v0.7.0 sidecar. The Crease application at the repository root has its own entry point.
* `source/luajit` and `source/decompiler` contain the MIT tools and license files. The decompiler has Linux file handling and a single-file CLI. The Windows notices in resources describe the upstream distribution.
* `resources/app/linux.js` detects Steam libraries and running game processes. `broadcast.js` and `broadcast.json` check public listings and verify selected downloads. Run the offline checks with `node test.cjs`.
* The two test scripts under resources/app are integration tests for a separately installed desktop preview. They require its private modules and runtime. No mod files are included.

Run `./source/rebuild.sh` with .NET 10 SDK, make and g++ 14. To test archive restoration, run `python3 source/roundtrip.py resources/engine/C26Customizer.Cli sample.luac` using a local LuaJIT bytecode sample and libzstd. The test generates its own archive.
