"""HTTP regression checks against a temporary DashLane process and SQLite database."""

import contextlib
import datetime
import html
import http.cookiejar
import json
import os
import pathlib
import re
import shutil
import socket
import sqlite3
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zoneinfo

app = pathlib.Path(__file__).resolve().parents[1] / 'bin/Debug/net8.0/DashLane.dll'
with tempfile.TemporaryDirectory(prefix='dashlane-smoke-') as tmp:
    isolated_app = pathlib.Path(tmp) / 'runtime'
    shutil.copytree(app.parent, isolated_app)
    app = isolated_app / app.name
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        port = sock.getsockname()[1]
    host = f'http://127.0.0.1:{port}'
    database = pathlib.Path(tmp) / 'smoke.db'
    with open(pathlib.Path(tmp) / 'app.log', 'w+') as log:
        process = subprocess.Popen(['dotnet', str(app), '--urls', host, '--environment', 'Development', '--hostBuilder:reloadConfigOnChange', 'false',
                                    '--ConnectionStrings:DashLane', f'Data Source={database}',
                                    '--Demo:Enabled', 'true', '--contentRoot', tmp, '--Operations:MemberIds:0', '1',
                                    '--Routing:BaseUrl', 'https://127.0.0.1:1'],
                                   cwd=tmp, stdout=log, stderr=subprocess.STDOUT,
                                   env={**os.environ, "DOTNET_USE_POLLING_FILE_WATCHER": "1",})
        try:
            def client():
                return urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
            def request(browser, path, data=None, headers=None):
                if isinstance(data, dict):
                    data = urllib.parse.urlencode(data).encode()
                try:
                    with browser.open(urllib.request.Request(host + path, data, headers or {}), timeout=15) as response:
                        return response.status, response.geturl(), response.read().decode()
                except urllib.error.HTTPError as error:
                    return error.code, error.geturl(), error.read().decode()
            def token(body):
                return re.search('name="__RequestVerificationToken"[^>]+value="([^"]+)"', body)[1]
            staff = client()
            for _ in range(450):
                try:
                    code, _, landing = request(staff, '/')
                    if code == 200: break
                    if code != 503: raise RuntimeError(f'Landing failed: {code} {landing[:450]}')
                except (OSError, urllib.error.URLError): pass
                if process.poll() is not None: raise RuntimeError('App exited')
                time.sleep(.2)
            else: raise RuntimeError('App did not start')
            with sqlite3.connect(database) as db:
                assert db.execute('select count(*) from PostedRides').fetchone()[0] == 55
                db.execute("UPDATE PostedRides SET AutoApproveRiders=0 WHERE DriverProfileId=1")
                listing, origin, destination, olat, olon, dlat, dlon, seats = db.execute("""
                    select Id, OriginAddress, DestinationAddress, OriginLatitude, OriginLongitude,
                    DestinationLatitude, DestinationLongitude, AvailableSeats
                    from PostedRides where DriverProfileId=1 order by DepartureTime limit 1
                    """).fetchone()
                db.commit()
            assert request(client(), '/uploads/licenses/old.jpg')[0] == 404
            assert request(client(), '/Account/ForgotPassword')[0] == 200
            def sign_in(email):
                browser = client()
                _, _, signin = request(browser, '/Home/SignIn')
                status, url, _ = request(browser, '/Home/SignIn', {'email':email, 'password':'DashLane2026!', '__RequestVerificationToken':token(signin)})
                assert status == 200 and '/SignIn' not in url, (status, url)
                return browser
            staff = sign_in('maya.lin@dashlane-demo.ca')
            driver = sign_in('devon.brooks@dashlane-demo.ca')
            assert request(staff, '/Operations')[0] == 200
            assert request(driver, '/Operations')[0] == 403
            status, _, active = request(staff, '/Driver/ActiveTrip/' + listing)
            assert status == 200 and 'Manage listing' in active and 'Simulate Incoming Rider Request' in active
            browser = client()
            _, _, recovered = request(browser, '/Account/ForgotPassword')
            status, _, result = request(browser, '/Account/ForgotPassword', {'email':'missing@example.com','__RequestVerificationToken':token(recovered)})
            assert status == 200 and 'reset link will arrive' in result
            def value(body, name):
                match = re.search(r'name="' + re.escape(name) + r'"[^>]*value="([^"]*)"', body)
                assert match, (name, body[:200])
                return html.unescape(match[1])
            def start_booking(browser, departure=None):
                _, _, page = request(browser, '/Rides/Request')
                data = {'__RequestVerificationToken': token(page), 'intent': 'continue',
                    'Form.OriginAddress': origin, 'Form.DestinationAddress': destination, 'Form.OriginLatitude': olat,
                    'Form.OriginLongitude': olon, 'Form.DestinationLatitude': dlat, 'Form.DestinationLongitude': dlon,
                    'Form.Passengers': '1', 'Form.Tier': 'Standard'}
                if departure:
                    data['Form.ScheduledLocal'] = departure
                status, url, quote = request(browser, '/Rides/Request', data)
                assert status == 200
                if not url.endswith('/Confirm'):
                    for key in ('Form.ExpectedFare', 'Form.ExpectedSurge'):
                        data[key] = value(quote, key)
                    status, url, quote = request(browser, '/Rides/Request', data)
                assert status == 200 and url.endswith('/Confirm'), (status, url)
                return quote
            def checkout(browser, confirm, posted=None):
                data = {'__RequestVerificationToken': token(confirm), 'Input.DraftId': value(confirm, 'Input.DraftId')}
                if posted:
                    data['Input.PostedRideId'] = posted
                status, url, review = request(browser, '/Rides/Confirm', data)
                assert status == 200 and url.endswith('/Checkout'), (status, url)
                booking = value(review, 'Input.DraftId')
                status, url, page = request(browser, '/Rides/Checkout', {
                    '__RequestVerificationToken': token(review), 'Input.DraftId': booking,
                    'Input.ExpectedTotal': value(review, 'Input.ExpectedTotal'), 'Input.Method': 'Card', 'intent': 'pay'})
                assert status == 200 and '/Status' in url, (status, url)
                return booking, page
            confirm = start_booking(driver)
            booking, page = checkout(driver, confirm, listing)
            assert 'Awaiting driver approval' in page
            assert request(staff, f'/api/driver/pending-request?postedRideId={listing}')[0] == 200
            with sqlite3.connect(database) as db:
                assert db.execute('select AvailableSeats from PostedRides where Id=?', (listing,)).fetchone()[0] == seats - 1
            result, _, body = request(staff, f'/api/driver/requests/{booking}/respond',
                json.dumps({'action':1}).encode(), {'Content-Type':'application/json', 'RequestVerificationToken':token(active)})
            assert result == 200, (result, body)
            with sqlite3.connect(database) as db:
                assert db.execute('select AvailableSeats from PostedRides where Id=?', (listing,)).fetchone()[0] == seats
            local = (datetime.datetime.now(zoneinfo.ZoneInfo('America/Toronto')) +
                     datetime.timedelta(minutes=10)).strftime('%Y-%m-%dT%H:%M')
            scheduled, page = checkout(driver, start_booking(driver, local))
            assert 'Dispatch scheduled' in page
            with sqlite3.connect(database) as db:
                db.execute('update RideBookings set ScheduledDepartureUtc=? where upper(Id)=upper(?)',
                    ('2000-01-01 00:00:00', scheduled))
                db.commit()
            for _ in range(10):
                time.sleep(.5)
                with sqlite3.connect(database) as db:
                    state = db.execute('select Status, DriverProfileId from RideBookings where upper(Id)=upper(?)',
                        (scheduled,)).fetchone()
                if state and state != (0, None): break
            assert state and state != (0, None), state
            print('HTTP smoke passed: demo startup, protected uploads, password recovery form, staff authorization, listing management, seat restoration, and scheduled dispatch.')
        except Exception:
            log.seek(0)
            print(log.read()[-7500:])
            raise
        finally:
            process.terminate()
            with contextlib.suppress(subprocess.TimeoutExpired): process.wait(5)
