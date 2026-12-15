#!/usr/bin/env bash
set -euo pipefail

client_dir=$1
server_dir=$2
output_dir=$3
archive_path=$4
repository_root=$5
runtime_identifier=$6
client_executable=$7
server_executable=$8

archive_path=$(realpath -m "$archive_path")

skip_file() {
	case "$1" in
	*.pdb | *.xml) return 0 ;;
	*) return 1 ;;
	esac
}

copy_tree() {
	local source=$1
	local destination=$2
	while IFS= read -r -d '' file; do
		skip_file "$file" && continue
		local relative=${file#"$source"/}
		local target="$destination/$relative"
		mkdir -p "$(dirname "$target")"
		cp -a "$file" "$target"
	done < <(find "$source" -type f -print0)
}

rm -rf "$output_dir" "$archive_path"
mkdir -p "$output_dir"
copy_tree "$client_dir" "$output_dir"

while IFS= read -r -d '' file; do
	skip_file "$file" && continue
	relative=${file#"$server_dir"/}
	target="$output_dir/$relative"
	if [ -e "$target" ]; then
		if ! cmp -s "$file" "$target"; then
			echo "::error::Conflicting publish output for '$relative': client and server produced different files. Refusing to overwrite." >&2
			exit 1
		fi
		continue
	fi
	mkdir -p "$(dirname "$target")"
	cp -a "$file" "$target"
done < <(find "$server_dir" -type f -print0)

cp "$repository_root/engine.toml" "$output_dir/engine.toml"
for package_directory in Assets Scripts; do
	source="$repository_root/package/$package_directory"
	[ -d "$source" ] || continue
	mkdir -p "$output_dir/package/$package_directory"
	cp -a "$source/." "$output_dir/package/$package_directory/"
done
# Ship an empty writable data root; never package local worlds, logs or player identity.
mkdir -p "$output_dir/package/data"
if [ -f "$repository_root/package/data/.gitkeep" ]; then
	cp "$repository_root/package/data/.gitkeep" "$output_dir/package/data/.gitkeep"
fi

# Framework-dependent publish carries all RID folders; keep only the target native set.
if [ -d "$output_dir/runtimes" ]; then
	find "$output_dir/runtimes" -mindepth 1 -maxdepth 1 -type d \
		! -name "$runtime_identifier" -exec rm -rf {} +
fi

for required in "$client_executable" "$server_executable" LunarRay.dll LunarRay.Server.dll \
	engine.toml package/Assets package/Scripts package/data; do
	if [ ! -e "$output_dir/$required" ]; then
		echo "::error::Distribution is missing required path: $required" >&2
		exit 1
	fi
done

chmod +x "$output_dir/$client_executable" "$output_dir/$server_executable"
command -v zip >/dev/null 2>&1 || {
	echo "::error::zip is required to preserve Linux executable permissions." >&2
	exit 1
}
(
	cd "$output_dir"
	zip -q -r "$archive_path" .
)
echo "Assembled $archive_path"
