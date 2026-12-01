# Needs the .NET 10 SDK and jq

# List recipes
default:
	@just --list

# Build the plugin
build:
	dotnet build --configuration Release --no-incremental

# Run the tests
test:
	dotnet test

# Build the release ZIP (same script as the CI)
package version:
	scripts/package.sh {{version}}

# Package, then unpack DLL + meta.json into <plugins-dir>/Healfin_<version>.0 (restart the server afterwards)
install version plugins-dir: (package version)
	rm -rf "{{plugins-dir}}"/Healfin_*
	unzip -qo dist/Jellyfin.Plugin.Healfin_12.4.zip -d "{{plugins-dir}}/Healfin_{{version}}.0"
