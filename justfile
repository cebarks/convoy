# SPT 3.x install (BepInEx 5 / Mono) — net472 target
spt_dir := env("TARKOV_DIR", "~/Games/SPTarkov2")
# SPT5 install (BepInEx 6 / IL2CPP) — net10.0 target
spt5_dir := env("SPT5_DIR", "~/Games/SPT5")
plugin_dir := spt5_dir / "BepInEx/plugins/Convoy"
plugin3_dir := spt_dir / "BepInEx/plugins/Convoy"

# Build both targets in debug mode
build:
    dotnet build -p:TarkovDir={{spt_dir}}/ -p:Spt5Dir={{spt5_dir}}/ -p:DeployAfterBuild=false

# Build both targets in release mode
release:
    dotnet build -c Release -p:TarkovDir={{spt_dir}}/ -p:Spt5Dir={{spt5_dir}}/ -p:DeployAfterBuild=false

# Build and copy the SPT5 (net10.0) plugin to the SPT5 install
deploy: release
    mkdir -p {{plugin_dir}}
    cp Convoy/bin/Release/net10.0/Convoy.dll {{plugin_dir}}/
    cp Convoy/bin/Release/net10.0/System.IO.Hashing.dll {{plugin_dir}}/
    cp Convoy/bin/Release/net10.0/Newtonsoft.Json.dll {{plugin_dir}}/

# Build and copy the SPT 3.x (net472) plugin to the old install
deploy3: release
    mkdir -p {{plugin3_dir}}
    cp Convoy/bin/Release/net472/Convoy.dll {{plugin3_dir}}/
    cp Convoy/bin/Release/net472/System.IO.Hashing.dll {{plugin3_dir}}/

# Remove build artifacts
clean:
    dotnet clean
    rm -rf Build/ Build-SPT5/
