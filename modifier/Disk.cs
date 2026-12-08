using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;

namespace Schneegans.Unattend;

public interface ITargetDiskSettings;

public record class InteractiveTargetDiskSettings : ITargetDiskSettings;

public record class ScriptTargetDiskSettings(
  string Script
) : ITargetDiskSettings;

public record class FixedTargetDiskSettings(
  int Index
) : ITargetDiskSettings;

public class GeneratedTargetDiskSettings : ITargetDiskSettings
{
  public GeneratedTargetDiskSettings(
    int? minSizeGiB = Constants.TargetDiskMinSizeGiB,
    int? maxSizeGiB = Constants.TargetDiskMaxSizeGiB,
    int? index = 0,
    bool assertNoPartitions = true,
    bool assertInterfaceType = false,
    bool assertMediaType = false
  )
  {
    if (minSizeGiB != null && maxSizeGiB != null && minSizeGiB > maxSizeGiB)
    {
      throw new ConfigurationException($"Value of '{nameof(minSizeGiB)}' ({minSizeGiB}) must be less than or equal to value of '{nameof(maxSizeGiB)}' ({maxSizeGiB}).");
    }

    MinSizeGiB = minSizeGiB;
    MaxSizeGiB = maxSizeGiB;
    Index = index;
    AssertNoPartitions = assertNoPartitions;
    AssertInterfaceType = assertInterfaceType;
    AssertMediaType = assertMediaType;
  }

  public int? MinSizeGiB { get; }

  public int? MaxSizeGiB { get; }

  public int? Index { get; }

  public bool AssertNoPartitions { get; }

  public bool AssertInterfaceType { get; }

  public bool AssertMediaType { get; }
}

public interface IPartitionSettings;

public record class CustomPartitionSettings(
  string Script
) : IPartitionSettings;

public record class UnattendedPartitionSettings(
  ITargetDiskSettings TargetDiskSettings,
  PartitionLayout PartitionLayout,
  RecoveryMode RecoveryMode,
  int SystemSize = Constants.SystemPartitionSize,
  int RecoverySize = Constants.RecoveryPartitionSize
) : IPartitionSettings;

public class InteractivePartitionSettings : IPartitionSettings;

public interface IInstallFromSettings;

public record class EditionInstallFromSettings(
  WindowsEdition Edition
) : IInstallFromSettings;

public record class IndexInstallFromSettings(
  int Index
) : IInstallFromSettings;

public record class NameInstallFromSettings(
  string Name
) : IInstallFromSettings;

public class InteractiveInstallFromSettings : IInstallFromSettings;

public interface IPESettings;

public record class DefaultPESettings(
  IEditionSettings EditionSettings,
  bool BypassRequirementsCheck,
  bool UseConfigurationSet
) : IPESettings;

public interface ICmdPESettings : IPESettings;

public record class GeneratePESettings(
  IPartitionSettings PartitionSettings,
  IInstallFromSettings InstallFromSettings,
  IPagingFileSettings PagingFileSettings,
  bool DisableDefender,
  bool Disable8Dot3Names,
  bool PauseBeforeFormatting,
  bool PauseBeforeReboot,
  bool CompactOs,
  bool SkipIntegrityCheck
) : ICmdPESettings;

public record class ScriptPESetttings(
  string Script
) : ICmdPESettings;

public interface IPagingFileSettings;

public class AutomaticPagingFileSettings : IPagingFileSettings;

public record class CustomPagingFileSettings(
  int InitialSizeMiB,
  int MaxSizeMiB
) : IPagingFileSettings;

public class NoPagingFileSettings : IPagingFileSettings;

static class Paths
{
  internal const string SoftwareMount = @"HKLM\mountSoftware";
  internal const string SystemMount = @"HKLM\mountSystem";
}

static class DriveLetters
{
  internal const char System = 'S';
  internal const char Windows = 'W';
  internal const char Recovery = 'R';
}

/// <summary>
/// A file that is created from within the PE PowerShell script.
/// </summary>
class DiskModifier(ModifierContext context) : Modifier(context)
{
  public override void Process()
  {
    if (Configuration.PESettings is DefaultPESettings d && d.UseConfigurationSet)
    {
      Document.SelectSingleNodeOrThrow("//u:UseConfigurationSet", NamespaceManager).InnerText = "true";
    }

    if (Configuration.PESettings is ICmdPESettings)
    {
      {
        string forbidden = Configuration.Components.Where(c => c.Key.Pass == Pass.windowsPE).Select(c => $"‘{c.Key.Component}’").JoinString(", ");
        if (forbidden.Length != 0)
        {
          throw new ConfigurationException($"Cannot create .cmd script with custom components ({forbidden}) for the ‘windowsPE’ pass. To load drivers in the PE stage, add them to the ‘$WinPEDriver$’ folder or use a custom script to run the ‘drvload.exe’ command.");
        }
      }

      foreach (var node in Document.SelectNodesOrEmpty($"/u:unattend/u:settings[@pass='{Pass.windowsPE}']/*", NamespaceManager))
      {
        node.RemoveSelf();
      }

      if (Configuration.UseNarrator)
      {
        GetAppender(CommandConfig.WindowsPE).Append(
          CommandBuilder.ShellCommand(@"start X:\Windows\System32\Narrator.exe")
        );
      }
    }

    List<string> lines = Configuration.PESettings switch
    {
      ScriptPESetttings script => Util.SplitLines(script.Script),
      GeneratePESettings generate => BuildPeScript(Configuration, generate, Generator),
      DefaultPESettings => [],
      _ => throw new NotSupportedException(),
    };
    var copy = (XmlElement)Document.SelectSingleNodeOrThrow("//s:PEScriptCopy", NamespaceManager);
    if (lines.Count > 0)
    {
      WritePeScript(lines, copy);
    }
    else
    {
      copy.RemoveSelf();
    }
  }

  /// <summary>
  /// Creates the PowerShell script that handles the PE stage of Windows Setup instead of setup.exe.
  /// </summary>
  private void WritePeScript(IEnumerable<string> lines, XmlElement copy)
  {
    copy.InsertTextWithIndentation(lines.JoinLines());

    CommandAppender appender = GetAppender(CommandConfig.WindowsPE);
    appender.Append(
      CommandBuilder.PowerShellCommand(
        "$xml = [xml]::new(); $xml.Load((Get-ItemProperty 'HKLM:\\System\\Setup').UnattendFile); $sb = [scriptblock]::Create($xml.unattend.Extensions.Build.PEScriptCopy); & $sb;"
      )
    );
  }

  internal static List<string> GetTargetDiskScript(GeneratedTargetDiskSettings g)
  {
    StringWriter writer = new();
    writer.WriteLine("""
      $acceptedDisks = @(Get-WmiObject -Namespace 'root\cimv2' -Class 'Win32_DiskDrive' | Where-Object {
        $true
      """);
    if (g.AssertInterfaceType)
    {
      writer.Write(" -and $_.InterfaceType -in @('IDE', 'SCSI')");
    }
    if (g.AssertMediaType)
    {
      writer.Write(" -and $_.MediaType -eq 'Fixed hard disk media'");
    }
    if (g.MinSizeGiB != null)
    {
      writer.Write($" -and $_.Size / 1GB -ge {g.MinSizeGiB}");
    }
    if (g.MaxSizeGiB != null)
    {
      writer.Write($" -and $_.Size / 1GB -le {g.MaxSizeGiB}");
    }
    if (g.Index != null)
    {
      writer.Write($" -and $_.Index -eq {g.Index}");
    }
    if (g.AssertNoPartitions)
    {
      writer.Write(" -and $_.Partitions -eq 0");
    }
    writer.WriteLine("""
      })
      Assert-Condition ($acceptedDisks.Count -gt 0) 'No disk satisfied the given criteria.'
      Assert-Condition ($acceptedDisks.Count -eq 1) "Several disks ($($acceptedDisks.Index -join ', ')) satisfied the given criteria."
      $TARGET_DISK = [int]$acceptedDisks[0].Index
      """);

    return Util.SplitLines(writer.ToString());
  }

  internal static List<string> GetDiskpartScript(UnattendedPartitionSettings settings)
  {
    string IfRecovery(string line)
    {
      return settings.RecoveryMode == RecoveryMode.Partition ? line : "";
    }

    string targetDisk = settings.TargetDiskSettings switch
    {
      FixedTargetDiskSettings f => f.Index.ToString(),
      GeneratedTargetDiskSettings or ScriptTargetDiskSettings or InteractiveTargetDiskSettings => "%TARGET_DISK%",
      _ => throw new NotSupportedException(),
    };

    return settings.PartitionLayout switch
    {
      PartitionLayout.MBR =>
      [
        $"SELECT DISK={targetDisk}",
        "CLEAN",
        $"CREATE PARTITION PRIMARY SIZE={settings.SystemSize}",
        @"FORMAT QUICK FS=NTFS LABEL=""System""",
        $"ASSIGN LETTER={DriveLetters.System}",
        "ACTIVE",
        "CREATE PARTITION PRIMARY",
        (IfRecovery($"SHRINK MINIMUM={settings.RecoverySize}")),
        @"FORMAT QUICK FS=NTFS LABEL=""Windows""",
        $"ASSIGN LETTER={DriveLetters.Windows}",
        (IfRecovery("CREATE PARTITION PRIMARY")),
        (IfRecovery(@"FORMAT QUICK FS=NTFS LABEL=""Recovery""")),
        (IfRecovery($"ASSIGN LETTER={DriveLetters.Recovery}")),
        (IfRecovery("SET ID=27"))
      ],
      PartitionLayout.GPT =>
      [
        $"SELECT DISK={targetDisk}",
        "CLEAN",
        "CONVERT GPT",
        $"CREATE PARTITION EFI SIZE={settings.SystemSize}",
        @"FORMAT QUICK FS=FAT32 LABEL=""System""",
        $"ASSIGN LETTER={DriveLetters.System}",
        "CREATE PARTITION MSR SIZE=16",
        "CREATE PARTITION PRIMARY",
        (IfRecovery($"SHRINK MINIMUM={settings.RecoverySize}")),
        @"FORMAT QUICK FS=NTFS LABEL=""Windows""",
        $"ASSIGN LETTER={DriveLetters.Windows}",
        (IfRecovery("CREATE PARTITION PRIMARY")),
        (IfRecovery(@"FORMAT QUICK FS=NTFS LABEL=""Recovery""")),
        (IfRecovery($"ASSIGN LETTER={DriveLetters.Recovery}")),
        (IfRecovery(@"SET ID=""de94bba4-06d1-4d40-a16a-bfd50179d6ac""")),
        (IfRecovery("GPT ATTRIBUTES=0x8000000000000001"))
      ],
      _ => throw new NotSupportedException()
    };
  }

  internal static List<string> BuildPeScript(Configuration configuration, GeneratePESettings pe, UnattendGenerator generator)
  {
    StringWriter writer = new();

    char[] letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray();
    char[] skippedDrives = ['A', 'B'];

    writer.WriteLine("""
      $ErrorActionPreference = 'Inquire'
      if (Get-Variable PSNativeCommandUseErrorActionPreference -ErrorAction SilentlyContinue) {
        $PSNativeCommandUseErrorActionPreference = $true
      }
      function Assert-Condition([bool] $condition, [string] $message) {
        if (-not $condition) {
          throw [System.InvalidOperationException]::new($message)
        }
      }
      """);

    {
      if (configuration.LanguageSettings is UnattendedLanguageSettings settings)
      {
        var pair = settings.LocaleAndKeyboard;
        writer.WriteLine($"""
          Write-Host "Setting keyboard layout for PE session"
          wpeutil.exe SetKeyboardLayout {pair.Locale.LCID}:{pair.Keyboard.Id}
          """);
      }
    }

    writer.WriteLine($$"""
      foreach ($drive in @('{{letters.Except([.. skippedDrives, DriveLetters.System, DriveLetters.Windows, DriveLetters.Recovery]).JoinString("','")}}')) {
        if (Test-Path "$drive`:\sources\install.wim") { $IMAGE_FILE = "$drive`:\sources\install.wim" }
        if (Test-Path "$drive`:\sources\install.esd") { $IMAGE_FILE = "$drive`:\sources\install.esd" }
        if (Test-Path "$drive`:\sources\install.swm") {
          $IMAGE_FILE = "$drive`:\sources\install.swm"
          $SWM_PARAM = "/SWMFile:$drive`:\sources\install*.swm"
        }
        if (Test-Path "$drive`:\autounattend.xml") { $XML_FILE = "$drive`:\autounattend.xml" }
        if (Test-Path "$drive`:\`$OEM`$") { $OEM_FOLDER = "$drive`:\`$OEM`$" }
        if (Test-Path "$drive`:\`$WinPEDriver`$") { $PEDRIVERS_FOLDER = "$drive`:\`$WinPEDriver`$" }
        if (Test-Path "$drive`:\`$WinPEPackage`$") { $MSU_FOLDER = "$drive`:\`$WinPEPackage`$" }
    """);
    if (configuration.VirtIoGuestTools)
    {
      writer.WriteLine("""
        if (Test-Path "$drive`:\virtio-win-guest-tools.exe") { $VIRTIO_DRIVE = "$drive`:" }
        """);
    }
    writer.WriteLine("""
      }
      Assert-Condition (-not [string]::IsNullOrWhiteSpace($IMAGE_FILE)) 'Could not locate install.wim, install.esd or install.swm.'
      if (-not $XML_FILE) {
        $XML_FILE = (Get-ItemProperty 'HKLM:\System\Setup').UnattendFile
      }
      Assert-Condition (Test-Path -LiteralPath $XML_FILE) 'Could not locate autounattend.xml.'

      """);

    writer.WriteLine("""
      $OS_VERSION = if ([Environment]::OSVersion.Version.Build -lt 20000) { '10' } else { '11' }

      """);

    writer.WriteLine("""
      if ($PEDRIVERS_FOLDER) {
          Write-Host "Loading drivers from $PEDRIVERS_FOLDER"
          Get-ChildItem -LiteralPath $PEDRIVERS_FOLDER -Filter '*.inf' -Recurse | ForEach-Object {
            drvload.exe $_.FullName
          }
      }

      """);

    if (configuration.VirtIoGuestTools)
    {
      writer.WriteLine("""
        if ($VIRTIO_DRIVE) {
            Write-Host "Loading VirtIO drivers from $VIRTIO_DRIVE"
            drvload.exe "$VIRTIO_DRIVE\vioscsi\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\vioscsi.inf"
            drvload.exe "$VIRTIO_DRIVE\viostor\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\viostor.inf"
            drvload.exe "$VIRTIO_DRIVE\NetKVM\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\netkvm.inf"
        }

        """);
    }

    {
      void RunTargetDiskScript(IEnumerable<string> lines)
      {
        writer.WriteLine("Write-Host 'Determining target disk'");
        foreach (string line in lines)
        {
          writer.WriteLine(line);
        }
      }

      if (pe.PartitionSettings is UnattendedPartitionSettings ups)
      {
        switch (ups.TargetDiskSettings)
        {
          case InteractiveTargetDiskSettings:
            writer.WriteLine("""
              @('list disk') | diskpart.exe
              do { $TARGET_DISK = Read-Host 'Enter index of the disk you want to install Windows to' } while ($TARGET_DISK -notmatch '^\d+$')

              """);
            break;

          case ScriptTargetDiskSettings stds:
            RunTargetDiskScript(Util.SplitLines(stds.Script));
            break;

          case GeneratedTargetDiskSettings gtds:
            RunTargetDiskScript(GetTargetDiskScript(gtds));
            break;

          case FixedTargetDiskSettings:
            break;

          default:
            throw new NotSupportedException();
        }
      }
    }

    {
      void CheckDriveLetterAssignments(IEnumerable<string> lines)
      {
        void CheckDriveLetterAssignment(char letter, string purpose)
        {
          Regex regex = new(@$"^\s*ASSIGN\s+LETTER((\s+)|(\s*=\s*))(({letter})|(""{letter}""))\s*$", RegexOptions.IgnoreCase);
          if (!lines.Any(regex.IsMatch))
          {
            throw new ConfigurationException($"Your diskpart script must contain a line such as ‘ASSIGN LETTER={letter}’ to assign the drive letter ‘{letter}:’ to the {purpose} partition.");
          }
        }
        CheckDriveLetterAssignment(DriveLetters.Windows, "Windows");
        CheckDriveLetterAssignment(DriveLetters.System, "system");
      }

      void CheckDiskpartScript(IEnumerable<string> lines)
      {
        CheckDriveLetterAssignments(lines);
      }

      void Execute(IEnumerable<string> lines, string message)
      {
        writer.WriteLine($"""
          Write-Host "{message}"
          """);
        if (pe.PauseBeforeFormatting)
        {
          writer.WriteLine("Read-Host 'Press Enter to continue'");
        }
        writer.WriteLine("@(");
        foreach (string line in lines)
        {
          writer.WriteLine($"  '{line.Trim().Replace("'", "''")}'");
        }
        writer.WriteLine("""
          ) | diskpart.exe

          """);
      }

      writer.WriteLine("""
        wpeutil.exe UpdateBootInfo
        $firmwareType = (Get-ItemPropertyValue 'HKLM:\System\CurrentControlSet\Control' 'PEFirmwareType')
        if ($firmwareType -eq 1) { $LAYOUT = 'MBR'; $FIRMWARE = 'BIOS' }
        elseif ($firmwareType -eq 2) { $LAYOUT = 'GPT'; $FIRMWARE = 'UEFI' }
        else { throw [System.InvalidOperationException]::new("Unexpected PEFirmwareType value $firmwareType.") }
        Write-Host "The computer is booted in $FIRMWARE mode, hence the target disk must be configured with the $LAYOUT partition layout"
        """);

      switch (pe.PartitionSettings)
      {
        case CustomPartitionSettings settings:
          {
            List<string> lines = Util.SplitLines(settings.Script);
            CheckDiskpartScript(lines);
            Execute(lines, "diskpart will now execute your script");
            break;
          }

        case UnattendedPartitionSettings settings:
          string message = "diskpart will now wipe, partition and format disk $TARGET_DISK";
          if (settings.PartitionLayout == PartitionLayout.Automatic)
          {
            foreach (PartitionLayout layout in new PartitionLayout[] { PartitionLayout.GPT, PartitionLayout.MBR })
            {
              List<string> lines = GetDiskpartScript(settings with { PartitionLayout = layout });
              CheckDiskpartScript(lines);
              writer.WriteLine($"if ($LAYOUT -eq '{layout}') {{");
              Execute(lines, message);
              writer.WriteLine("}");
            }
          }
          else
          {
            List<string> lines = GetDiskpartScript(settings);
            CheckDiskpartScript(lines);
            Execute(lines, message);
          }
          break;

        case InteractivePartitionSettings settings:
          {
            writer.WriteLine($"""
              Write-Host "Press Shift+F10 to open a new console window, then use diskpart to partition and format the disk manually. Make sure to assign the drive letters {DriveLetters.Windows} and {DriveLetters.System} to the Windows and system partitions, respectively. When finished, continue with Windows Setup in this window."
              Read-Host 'Press Enter to continue'
              """);
            break;
          }

        default:
          throw new NotSupportedException();
      }
    }

    switch (pe.InstallFromSettings)
    {
      case IndexInstallFromSettings indexSettings:
        writer.WriteLine($"""
          $IMG_PARAM = @('/Index:{indexSettings.Index}')
          """);
        break;

      case NameInstallFromSettings nameSettings:
        writer.WriteLine($"""
          $IMG_PARAM = @('/Name:{nameSettings.Name}')
          """);
        break;

      case InteractiveInstallFromSettings:
        writer.WriteLine("""
          & dism.exe /Get-WimInfo /WimFile:$IMAGE_FILE
          do { $CHOICE = Read-Host 'Enter index of the image you want to install' } while ($CHOICE -notmatch '^\d+$')
          $IMG_PARAM = "/Index:$CHOICE"
          """);
        break;

      case EditionInstallFromSettings editionSettings:
        writer.WriteLine($"""
          $IMG_PARAM = @('/Name:Windows {editionSettings.Edition.DisplayName}')
          """);
        break;
      default:
        throw new NotSupportedException();
    }

    writer.WriteLine($$"""
      Write-Host "Applying Windows image to target disk"
      $imageArguments = @('/Apply-Image', "/ImageFile:$IMAGE_FILE")
      if ($SWM_PARAM) { $imageArguments += $SWM_PARAM }
      $imageArguments += $IMG_PARAM
      $imageArguments += '/ApplyDir:{{DriveLetters.Windows}}:\'
      {{(pe.CompactOs ? "$imageArguments += '/Compact'" : "")}}
      {{(pe.SkipIntegrityCheck ? "" : "$imageArguments += @('/CheckIntegrity', '/Verify')")}}
      & dism.exe @imageArguments

      Write-Host "Making system partition bootable"
      bcdboot.exe '{{DriveLetters.Windows}}:\Windows' /s '{{DriveLetters.System}}:'
      if ($LAYOUT -eq 'GPT') {
          bcdedit.exe /set '{fwbootmgr}' bootsequence '{bootmgr}'
      }

      if ($MSU_FOLDER) {
          Write-Host "Adding packages from $MSU_FOLDER to new installation"
//          dism.exe /Add-Package /Image:{DriveLetters.Windows}:\ /PackagePath:$MSU_FOLDER /ScratchDir:{DriveLetters.Windows}:\Windows\Temp || call :fail "dism.exe encountered an error."
          Add-WindowsPackage -Path '{{DriveLetters.Windows}}:\' -PackagePath $MSU_FOLDER -ScratchDir '{{DriveLetters.Windows}}:\Windows\Temp' -ErrorAction Stop
      }

      """);

    {
      void DeleteWinRE()
      {
        writer.WriteLine($"""
        Write-Host "Deleting winre.wim file to avoid creation of recovery partition"
        Remove-Item -LiteralPath '{DriveLetters.Windows}:\Windows\System32\Recovery\winre.wim' -Force -ErrorAction SilentlyContinue

        """);
      }

      switch (pe.PartitionSettings)
      {
        case UnattendedPartitionSettings settings:
          switch (settings.RecoveryMode)
          {
            case RecoveryMode.None:
              DeleteWinRE();
              break;
            case RecoveryMode.Partition:
              // Nothing to do – Windows will automatically install RE on the recovery partition
              break;
            default:
              throw new NotSupportedException();
          }
          break;
        case CustomPartitionSettings settings:
          string[] keywords = [
            "SET ID=27",
            @"LABEL=""Recovery""",
            @"SET ID=""de94bba4-06d1-4d40-a16a-bfd50179d6ac"""
            ];
          if (!keywords.Any(keyword => settings.Script.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
          {
            DeleteWinRE();
          }
          break;
      }
    }

    writer.WriteLine($"""
      Write-Host "Copying answer file to target disk"
      New-Item -ItemType Directory -Path '{DriveLetters.Windows}:\Windows\Panther' -Force | Out-Null
      Copy-Item -LiteralPath $XML_FILE -Destination '{DriveLetters.Windows}:\Windows\Panther\unattend.xml' -Force

      """);

    writer.WriteLine($$"""
      if ($PEDRIVERS_FOLDER) {
          Write-Host "Adding drivers from $PEDRIVERS_FOLDER to new installation"
          dism.exe /Add-Driver '/Image:{{DriveLetters.Windows}}:\' "/Driver:$PEDRIVERS_FOLDER" /Recurse
      }

      """);

    if (configuration.VirtIoGuestTools)
    {
      writer.WriteLine($$"""
        if ($VIRTIO_DRIVE) {
            Write-Host "Adding VirtIO drivers from $VIRTIO_DRIVE to new installation"
            dism.exe /Add-Driver '/Image:{{DriveLetters.Windows}}:\' "/Driver:$VIRTIO_DRIVE\vioscsi\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\vioscsi.inf"
            dism.exe /Add-Driver '/Image:{{DriveLetters.Windows}}:\' "/Driver:$VIRTIO_DRIVE\viostor\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\viostor.inf"
            dism.exe /Add-Driver '/Image:{{DriveLetters.Windows}}:\' "/Driver:$VIRTIO_DRIVE\NetKVM\w$OS_VERSION\$env:PROCESSOR_ARCHITECTURE\netkvm.inf"
        }

        """);
    }

    {
      if (configuration.TimeZoneSettings is ExplicitTimeZoneSettings settings)
      {
        writer.WriteLine($$"""
          Write-Host "Setting time zone"
          dism.exe '/Image:{{DriveLetters.Windows}}:\' '/Set-TimeZone:{{settings.TimeZone.Id}}'

          """);
      }
    }

    writer.WriteLine($"""
      reg.exe LOAD {Paths.SystemMount} {DriveLetters.Windows}:\Windows\System32\config\SYSTEM
      reg.exe LOAD {Paths.SoftwareMount} {DriveLetters.Windows}:\Windows\System32\config\SOFTWARE

      """);

    if (pe.Disable8Dot3Names)
    {
      writer.WriteLine($"""
        Write-Host "Disabling 8.3 file names"
        fsutil.exe 8dot3name set {DriveLetters.Windows}: 1
        fsutil.exe 8dot3name strip /s /f {DriveLetters.Windows}:\
        reg.exe ADD HKLM\mountSystem\ControlSet001\Control\FileSystem /v NtfsDisable8dot3NameCreation /t REG_DWORD /d 1 /f

        """);
    }

    if (pe.DisableDefender)
    {
      writer.WriteLine($"""
        Write-Host "Disabling Windows Defender"
        for %%s in (Sense WdBoot WdFilter WdNisDrv WdNisSvc WinDefend) do reg.exe ADD HKLM\mountSystem\ControlSet001\Services\%%s /v Start /t REG_DWORD /d 4 /f

        """);
    }

    if (configuration.DisableWpbt)
    {
      writer.WriteLine($"""
        Write-Host "Disabling WPBT"
        reg.exe add "HKLM\mountSystem\ControlSet001\Control\Session Manager" /v DisableWpbtExecution /t REG_DWORD /d 1 /f

        """);
    }
    {
      void ConfigurePagingFile(string data)
      {
        writer.WriteLine($"""
          Write-Host "Configuring paging file"
          reg.exe add "HKLM\mountSystem\ControlSet001\Control\Session Manager\Memory Management" /v PagingFiles /t REG_MULTI_SZ /f {data}

          """);
      }

      switch (pe.PagingFileSettings)
      {
        case AutomaticPagingFileSettings:
          break;
        case NoPagingFileSettings:
          ConfigurePagingFile("");
          break;
        case CustomPagingFileSettings pfs:
          ConfigurePagingFile($@"C:\pagefile.sys {pfs.InitialSizeMiB} {pfs.MaxSizeMiB}");
          break;
      }
    }
    {
      if (configuration.LanguageSettings is UnattendedLanguageSettings settings)
      {
        GeoLocation location = settings.GeoLocation;
        writer.WriteLine($"""
          Write-Host "Setting device setup region to {location.DisplayName} (GeoID {location.Id})"
          reg.exe ADD "HKLM\mountSoftware\Microsoft\Windows\CurrentVersion\Control Panel\DeviceRegion" /v DeviceRegion /t REG_DWORD /d {location.Id} /f

          """);
      }
    }

    {
      writer.WriteLine($$"""
        $ROBOCOPY_ARGS = @('/E', '/XX', '/COPY:DAT', '/DCOPY:DAT', '/R:0')
        if ($OEM_FOLDER) {
            Write-Host "Copying contents of $OEM_FOLDER"
            if (Test-Path -LiteralPath "$OEM_FOLDER\`$`$") {
              robocopy.exe "$OEM_FOLDER\`$`$" '{{DriveLetters.Windows}}:\Windows' $ROBOCOPY_ARGS
            }
            if (Test-Path -LiteralPath "$OEM_FOLDER\`$1") {
              robocopy.exe "$OEM_FOLDER\`$1" '{{DriveLetters.Windows}}:\' $ROBOCOPY_ARGS
            }
            foreach ($drive in @('{{letters.Except(skippedDrives).JoinString("','")}}')) {
              if (Test-Path -LiteralPath "$OEM_FOLDER\$drive") {
                robocopy.exe "$OEM_FOLDER\$drive" "$drive`:\" $ROBOCOPY_ARGS
              }
            }
        }

        """);
    }

    if (pe.PauseBeforeReboot)
    {
      writer.WriteLine("Read-Host 'Press Enter to continue'");
    }
    writer.WriteLine("""
      reg.exe UNLOAD {{Paths.SystemMount}}
      reg.exe UNLOAD {{Paths.SoftwareMount}}

      wpeutil.exe reboot
      """);

    return Util.SplitLines(writer.ToString());
  }
}
