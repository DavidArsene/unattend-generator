{
  pkgs ? import <nixpkgs> { },
}:

pkgs.mkShell {
  packages = with pkgs; [
    dotnet-sdk_11
  ];

  shellHook = ''
    dotnet --list-sdks
  '';
}
