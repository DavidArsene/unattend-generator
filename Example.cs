using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Xml;
using System.IO;

namespace Schneegans.Unattend;

class Example
{
  public static void Main(string[] args)
  {
    UnattendGenerator generator = new();
    Dictionary<StartFolder, bool> startFolders = generator.StartFolders.Values
      .ToDictionary(folder => folder, _ => false);
    startFolders[generator.StartFolders["FileExplorer"]] = true;
    startFolders[generator.StartFolders["Settings"]] = true;

    XmlDocument xml = generator.GenerateXml(
      Configuration.Default with
      {
        LanguageSettings = new UnattendedLanguageSettings(
          ImageLanguage: generator.Lookup<ImageLanguage>("en-US"),
          LocaleAndKeyboard: new LocaleAndKeyboard(
            generator.Lookup<UserLocale>("en-US"),
            generator.Lookup<KeyboardIdentifier>("00000409")
          ),
          LocaleAndKeyboard2: new LocaleAndKeyboard(
            generator.Lookup<UserLocale>("ro-RO"),
            generator.Lookup<KeyboardIdentifier>("00010418")
          ),
          LocaleAndKeyboard3: null,
          GeoLocation: generator.Lookup<GeoLocation>("200")
        ),
        PESettings = new GeneratePESettings(
          PartitionSettings: new UnattendedPartitionSettings(
            TargetDiskSettings: new FixedTargetDiskSettings(0),
            PartitionLayout: PartitionLayout.Automatic,
            RecoveryMode: RecoveryMode.None,
            SystemSize: 300
          ),
          InstallFromSettings: new InteractiveInstallFromSettings(),
          PagingFileSettings: new AutomaticPagingFileSettings(),
          DisableDefender: false,
          Disable8Dot3Names: true,
          PauseBeforeFormatting: true,
          PauseBeforeReboot: false,
          CompactOs: false,
          SkipIntegrityCheck: true
        ),
        ActivationKey = new ProductKey("D764K-2NDRG-47T6Q-P8T8W-YP6DF"),
        AccountSettings = new InteractiveLocalAccountSettings(),
        PasswordExpirationSettings = new UnlimitedPasswordExpirationSettings(),
        ComputerNameSettings = new CustomComputerNameSettings("AAAAAAAA"),
        WifiSettings = new SkipWifiSettings(),
        ExpressSettings = ExpressSettingsMode.Interactive,
        ProcessorArchitectures = [ProcessorArchitecture.amd64],
        BypassNetworkCheck = false,
        EnableLongPaths = true,
        HardenSystemDriveAcl = true,
        DeleteJunctions = true,
        AllowPowerShellScripts = true,
        DisableLastAccess = true,
        PreventDeviceEncryption = true,
        DisableAutomaticRestartSignOn = true,
        DisableSac = true,
        DisableSmartScreen = true,
        DisableFastStartup = true,
        ShowFileExtensions = true,
        LaunchToThisPC = true,
        ShowEndTask = true,
        TaskbarSearch = TaskbarSearchMode.Box,
        LeftTaskbar = true,
        HideTaskViewButton = true,
        HideFiles = HideModes.None,
        VirtIoGuestTools = true,
        Bloatwares = ImmutableList.CreateRange(
          new[]
          {
            "Remove3DViewer", "RemoveBingSearch", "RemoveClipchamp",
            "RemoveCopilot", "RemoveCortana", "RemoveDevHome",
            "RemoveWindowsHello", "RemoveFamily", "RemoveFeedbackHub",
            "RemoveGameAssist", "RemoveGetHelp", "RemoveHandwriting",
            "RemoveInternetExplorer", "RemoveMailCalendar", "RemoveMaps",
            "RemoveMathInputPanel", "RemoveMediaFeatures", "RemoveMixedReality",
            "RemoveZuneVideo", "RemoveNews", "RemoveOffice365", "RemoveOneNote",
            "RemoveOutlook", "RemovePaint", "RemovePaint3D", "RemovePeople",
            "RemovePhotos", "RemovePowerAutomate", "RemovePowerShell2",
            "RemoveRecall", "RemoveRdpClient", "RemoveSkype", "RemoveSolitaire",
            "RemoveSpeech", "RemoveStepsRecorder", "RemoveTeams", "RemoveToDo",
            "RemoveWallet", "RemoveWeather",
            "RemoveWindowsMediaPlayer", "RemoveZuneMusic", "RemoveWordPad",
            "RemoveXboxApps", "RemoveYourPhone",
          }.Select(generator.Lookup<Bloatware>)
        ),
        StartFolderSettings = new CustomStartFolderSettings(
          startFolders
        )
      }
    );

    File.WriteAllBytes("./resultunattend.xml", UnattendGenerator.Serialize(xml));
  }
}
