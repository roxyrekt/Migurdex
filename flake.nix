{
  description = "Migurdex - Terminal-based Turkish anime search, streaming, and download tool";

  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";
  };

  outputs =
    { self, nixpkgs }:
    let
      supportedSystems = [
        "x86_64-linux"
        "aarch64-linux"
      ];

      forAllSystems = nixpkgs.lib.genAttrs supportedSystems;

      version = "0.0.0-nix.${self.shortRev or "dirty"}";
    in
    {
      packages = forAllSystems (
        system:
        let
          pkgs = import nixpkgs { inherit system; };
          migurdex-bin = pkgs.callPackage ./nix/package-bin.nix { };
          migurdex-src = pkgs.callPackage ./nix/package.nix { inherit version; };
        in
        {
          migurdex = migurdex-bin;
          inherit migurdex-bin migurdex-src;
          default = migurdex-bin;
        }
      );

      apps = forAllSystems (system: {
        default = {
          type = "app";
          program = "${self.packages.${system}.default}/bin/migurdex";
          meta = self.packages.${system}.default.meta;
        };
        migurdex-bin = {
          type = "app";
          program = "${self.packages.${system}.migurdex-bin}/bin/migurdex";
          meta = self.packages.${system}.migurdex-bin.meta;
        };
        migurdex-src = {
          type = "app";
          program = "${self.packages.${system}.migurdex-src}/bin/migurdex";
          meta = self.packages.${system}.migurdex-src.meta;
        };
      });

      overlays.default = final: _prev: {
        migurdex = final.callPackage ./nix/package-bin.nix { };
        migurdex-bin = final.callPackage ./nix/package-bin.nix { };
        migurdex-src = final.callPackage ./nix/package.nix { inherit version; };
      };

      devShells = forAllSystems (
        system:
        let
          pkgs = import nixpkgs { inherit system; };
        in
        {
          default = pkgs.mkShell {
            name = "migurdex-dev";

            packages = with pkgs; [
              dotnetCorePackages.sdk_10_0
              rustc
              cargo
              rustfmt
              clippy
              cmake
              git
              perl
              pkg-config
              clang
              llvmPackages.libclang
              zstd
              mpv
              yt-dlp
              ffmpeg
              python3
            ];

            DOTNET_ROOT = "${pkgs.dotnetCorePackages.sdk_10_0}/share/dotnet";
            DOTNET_CLI_TELEMETRY_OPTOUT = "1";
            LIBCLANG_PATH = "${pkgs.llvmPackages.libclang.lib}/lib";
          };
        }
      );
    };
}
