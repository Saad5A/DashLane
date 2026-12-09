# DashLane

ASP.NET Core 8 MVC ride sharing with SQLite and SignalR. Copy the relevant settings from `.env.example` into your local configuration and run `dotnet run`.

- Fresh installations start without demo listings. Set `Demo__Enabled=true` in Development to seed sample rides and enable the dispatch simulator. Existing seeded listings are retired and sample sign-ins are disabled when demo mode is off.
- Set `Operations__MemberIds__0` to the database member ID of a designated operator. Additional staff use consecutive indexes. Open `/Operations` to review identities and driver documents, record the results of staff background checks, handle safety reports, and manage fares and promotions.
- Driver applicants with older public licence uploads should resubmit through the private upload form. The previous public download paths are blocked. Review existing files under `wwwroot/uploads/licenses` for cleanup before deployment.
- Set SMTP and the HTTPS public site origin for password recovery. Set a monitored safety address to receive alerts for urgent reports. Members can also opt to alert a saved emergency contact. Reports remain available in Operations even when email delivery is unavailable.
- Checkout records test transactions.

Run `dotnet build` then `python3 Tests/smoke.py` to exercise the HTTP flows against a disposable database and localhost port.
