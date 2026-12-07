# PPS Automation Revit

PPS ShopTools is a Windows add-in for Autodesk Revit that automates
dimensioning of precast concrete columns, beams, and walls.

The add-in provides one **Smart Dimensioning** command. It analyzes the selected
part or assembly, presents the dimensions detected in the active view, and
places the selected dimensions with labels.

## Features

- Supports precast column, beam, and wall elements.
- Supports Elevation, Section and Detail Plan views.
- Selects the part or assembly before displaying the dimension options.
- Builds the options list from geometry and reinforcement detected in the
  selection.
- Allows users to choose available dimensions, edit labels, and arrange
  dimension rows where supported.
- Reports dimensions or references that could not be placed in the active view.

## Requirements and supported version

### For development

- Windows x64.
- Autodesk Revit 2025 and its matching Revit API assemblies.
- .NET 10 SDK for building this project.
- Git to clone the repository.

The project targets `net10.0-windows` and x64. The API references in
`StructAutoDetailing.csproj` currently point to:

```text
C:\Program Files\Autodesk\Revit 2025\RevitAPI.dll
C:\Program Files\Autodesk\Revit 2025\RevitAPIUI.dll
```

The referenced Revit API assemblies must match the Revit version/build against
which the add-in will run. The project documentation targets the Revit 2025.5
API/runtime. If Revit is installed elsewhere, update both `HintPath` values
before building.

### For customers

- A compatible Revit 2025 installation is required.
- Customers do not need Git, Visual Studio, the .NET SDK, or the Revit API DLLs
  to install the built add-in.
- Do not distribute `RevitAPI.dll` or `RevitAPIUI.dll`; Revit provides these
  host assemblies.

For other Revit major versions, build and test a version of the add-in against
that version's API and runtime. Do not assume a DLL built for Revit 2025 is
compatible with another Revit year.

## Repository layout

- `App.cs` — Revit application entry point and ribbon registration.
- `SmartDimensioningCommand.cs` — unified Smart Dimensioning command.
- `StructAutoDetailing.csproj` — target framework, architecture, and local API
  references.
- `StructAuto.addin` — local development manifest; its assembly path is
  specific to the developer machine and must not be copied unchanged to
  customers.
- `commands/` — supporting Revit commands.

## Build from source

Clone the repository and build from PowerShell:

```powershell
git clone https://github.com/lushdash-sh/PPS_Automation_Revit.git
Set-Location .\PPS_Automation_Revit
dotnet restore .\StructAutoDetailing.csproj
dotnet build .\StructAutoDetailing.csproj --configuration Release
```

The Release assembly is produced at:

```text
bin\Release\net10.0-windows\StructAutoDetailing.dll
```

There are no third-party `PackageReference` dependencies in the project. The
Revit API assemblies are resolved from the local Revit installation at build
time and are not copied beside the add-in because their references have
`Private` set to `false`.

If the build reports that `RevitAPI.dll` or `RevitAPIUI.dll` cannot be found,
confirm Revit 2025 is installed and that the `HintPath` values in the project
file point to its API assemblies.

## Deploy to a customer PC

Revit discovers add-ins through `.addin` manifest files. The manifest contains
the full path to the add-in DLL and the class Revit loads.

### Recommended: per-user installation

Install separately for each Windows user. This normally does not require
administrator access.

1. Close Revit.
2. Copy `StructAutoDetailing.dll` from the Release output to a stable location
   on the customer's PC. For example:

   ```text
   %LOCALAPPDATA%\PPS\SmartDimensioning\StructAutoDetailing.dll
   ```

3. Create the Revit 2025 add-ins folder if it does not exist:

   ```text
   %APPDATA%\Autodesk\Revit\Addins\2025
   ```

4. Create `StructAutoDetailing.addin` in that folder. Replace the example
   assembly path with the actual expanded path on that PC:

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <RevitAddIns>
     <AddIn Type="Application">
       <Name>PPS Smart Dimensioning</Name>
       <Assembly>C:\Users\Customer\AppData\Local\PPS\SmartDimensioning\StructAutoDetailing.dll</Assembly>
       <AddInId>b84a9e25-15a0-410a-814a-71eaec8b6c45</AddInId>
       <FullClassName>StructAutoDetailing.App</FullClassName>
       <VendorId>ABCD</VendorId>
       <VendorDescription>Your organization</VendorDescription>
     </AddIn>
   </RevitAddIns>
   ```

   Replace `ABCD` with the publisher's valid four-character vendor identifier
   and update the vendor description. Keep the same `AddInId` when issuing
   updates to this product; use a different GUID only for a separate add-in.
   The assembly path must be a real absolute path; do not leave the example
   customer name or use the developer's path from the checked-in manifest.

5. Start Revit. The **PPS Shop Tools** tab should contain the **Smart
   Dimensioning** button.

### Machine-wide installation

An installer can install the DLL in a protected product folder such as
`C:\Program Files\PPS\SmartDimensioning` and place the manifest in:

```text
C:\ProgramData\Autodesk\Revit\Addins\2025
```

This makes the add-in available to all Windows users on that PC and generally
requires administrator privileges.

### Installer and updates

For commercial distribution, package the DLL and manifest in an installer
(for example, an MSI or Inno Setup installer). The installer should:

- Detect or ask for the supported Revit year.
- Copy the DLL to a stable installation folder.
- Write the `.addin` manifest with the correct absolute assembly path.
- Use the product's stable AddInId and valid vendor identity.
- Support upgrades and uninstalling both the manifest and DLL.

Close Revit before replacing an installed DLL. Do not include PDB files,
`bin`/`obj` intermediate files, or Autodesk's Revit API DLLs in the customer
package. For a managed commercial release, sign the installer and add-in with
the publisher's code-signing certificate and test the installer on a clean PC
with only the supported Revit version installed.

## Using Smart Dimensioning

1. Open a column, beam, or wall view in Elevation, Section, Detail, Floor Plan,
   Engineering Plan, or Ceiling Plan.
2. Open **PPS Shop Tools** and click **Smart Dimensioning**.
3. Select the part or assembly in the active view.
4. Review the detected dimensions in the options dialog. Choose the dimensions
   to place, edit labels, and arrange rows where those controls are available.
5. Confirm the dialog. The command creates the selected dimensions and labels
   in the active view and reports any items it cannot place.

## Troubleshooting

- **Button is missing:** Confirm the `.addin` manifest is in the add-ins folder
  for the installed Revit year, its `<Assembly>` path exists, and Revit was
  restarted after installation.
- **Add-in fails to load:** Confirm the customer has a compatible Revit 2025
  build, the DLL targets the correct Revit API/runtime, and the manifest's
  `<FullClassName>` is `StructAutoDetailing.App`.
- **Build cannot find the Revit API:** Install the matching Revit version on
  the development PC or correct the API `HintPath` entries in
  `StructAutoDetailing.csproj`.
- **A dimension is not offered or placed:** Confirm the selected component is
  visible in the active view and review the command's diagnostics. Detection
  and valid dimension references depend on the element geometry and view.
