# ResolveDuck releases

The user wants each completed app update published to GitHub. Bump the app version in src/ResolveDuck.App/ResolveDuck.App.csproj for a shippable update, using the next patch version by default. Run the relevant checks, land the completed update on main, and verify that the release workflow publishes that version with Windows x64 and ARM64 ZIPs and SHA-256 checksums. Report the release link once it is live.
