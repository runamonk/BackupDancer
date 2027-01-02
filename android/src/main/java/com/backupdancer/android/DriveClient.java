package com.backupdancer.android;

import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.nio.charset.StandardCharsets;

class DriveClient {
    private static final String API = "https://www.googleapis.com/drive/v3/";
    private static final String UPLOAD = "https://www.googleapis.com/upload/drive/v3/";
    static final String FOLDER = "application/vnd.google-apps.folder";
    private static final int CHUNK = 1024 * 1024;
    private static final Object PARENT_LOCK = new Object();

    interface Check {
        void run() throws IOException;
    }

    interface SaveSession {
        void save(String url) throws IOException;
    }

    interface UploadProgress {
        void update(long confirmed, long justSent);
    }

    static final class RetryLater extends IOException {
        RetryLater(String message) { super(message); }
    }

    static final class Rejected extends IOException {
        final int code;
        Rejected(int code, String message) { super(message); this.code = code; }
    }

    record Response(int code, String body, String location, String range) {
        JSONObject json() throws org.json.JSONException {
            return new JSONObject(body);
        }
    }

    private final ConnectivityManager connectivity;
    private final boolean wifi;
    private final String token;
    private final Check check;

    DriveClient(ConnectivityManager connectivity, boolean wifi, String token, Check check) {
        this.connectivity = connectivity;
        this.wifi = wifi;
        this.token = token;
        this.check = check;
    }

    static boolean connected(ConnectivityManager connectivity, boolean wifi) {
        return network(connectivity, wifi) != null;
    }

    private static Network network(ConnectivityManager connectivity, boolean wifi) {
        Network network = connectivity.getActiveNetwork();
        if (network == null) return null;
        NetworkCapabilities capabilities = connectivity.getNetworkCapabilities(network);
        if (capabilities == null || !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                || !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)) return null;
        if (wifi && (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                || !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN))) return null;
        return network;
    }

    JSONObject account() throws Exception {
        return json("GET", API + "about?fields=user(permissionId,emailAddress)", null).getJSONObject("user");
    }

    String id() throws Exception {
        return json("GET", API + "files/generateIds?count=1", null).getJSONArray("ids").getString(0);
    }

    JSONObject file(String id) throws Exception {
        return file(id, "id,name,trashed,parents");
    }

    JSONObject checksum(String id) throws Exception {
        return file(id, "trashed,size,sha256Checksum");
    }

    private JSONObject file(String id, String fields) throws Exception {
        try {
            JSONObject result = json("GET", API + "files/" + id + "?fields=" + fields, null);
            return result.optBoolean("trashed") ? null : result;
        } catch (Rejected error) {
            if (error.code != 404) throw error;
            return null;
        }
    }

    JSONObject writableFolder(String id) throws Exception {
        JSONObject folder;
        try {
            folder = json("GET", API + "files/" + Uri.encode(id)
                    + "?supportsAllDrives=true&fields=id,name,mimeType,driveId,trashed,capabilities(canAddChildren)", null);
        } catch (Rejected rejected) {
            if (rejected.code != 404 && rejected.code != 403) throw rejected;
            throw new IOException("Backup Dancer can’t open this Drive folder. Choose it again or use a My Drive path.");
        }
        if (!FOLDER.equals(folder.optString("mimeType")) || folder.optBoolean("trashed")) {
            throw new IOException("Choose an existing Google Drive folder.");
        }
        if (!folder.optString("driveId").isEmpty()) {
            throw new IOException("Choose a folder in My Drive. Shared drives are not supported.");
        }
        JSONObject permissions = folder.optJSONObject("capabilities");
        if (permissions == null || !permissions.optBoolean("canAddChildren")) {
            throw new IOException("You don’t have permission to add files to this Drive folder.");
        }
        return folder;
    }
    String parent(String parent, String name) throws Exception {
        synchronized (PARENT_LOCK) {
            String existing = folderNamed(parent, name);
            if (existing != null) return existing;
            String id = id();
            folder(id, parent, name);
            return id;
        }
    }

    // Oldest first. Under drive.file this only finds what Backup Dancer created.
    JSONArray named(String parent, String name) throws Exception {
        String escaped = name.replace("\\", "\\\\").replace("'", "\\'");
        String query = "'" + parent + "' in parents and name = '" + escaped + "' and trashed = false";
        String url = API + "files?fields=nextPageToken,files(id,mimeType,size,sha256Checksum)&orderBy=createdTime&q="
                + Uri.encode(query);
        JSONArray result = new JSONArray();
        String page = "";
        do {
            JSONObject response = json("GET", page.isEmpty() ? url : url + "&pageToken=" + Uri.encode(page), null);
            JSONArray files = response.getJSONArray("files");
            for (int index = 0; index < files.length(); index++) result.put(files.getJSONObject(index));
            page = response.optString("nextPageToken");
        } while (!page.isEmpty());
        return result;
    }

    String folderNamed(String parent, String name) throws Exception {
        JSONArray matches = named(parent, name);
        for (int index = 0; index < matches.length(); index++) {
            JSONObject match = matches.getJSONObject(index);
            if (FOLDER.equals(match.optString("mimeType"))) return match.getString("id");
        }
        return null;
    }

    void folder(String id, String parent, String name) throws Exception {
        JSONObject data = metadata(name, parent).put("id", id).put("mimeType", FOLDER);
        try {
            json("POST", API + "files?fields=id", data);
        } catch (Rejected error) {
            if (error.code != 409 || file(id) == null) throw error;
        }
    }

    void move(String id, JSONObject current, String parent, String name) throws Exception {
        String old = current.optJSONArray("parents") == null ? "" : current.getJSONArray("parents").optString(0);
        String url = API + "files/" + id + "?fields=id";
        if (!parent.equals(old)) {
            url += "&addParents=" + Uri.encode(parent);
            if (!old.isEmpty()) url += "&removeParents=" + Uri.encode(old);
        }
        json("PATCH", url, new JSONObject().put("name", name));
    }

    void trash(String id) throws Exception {
        try {
            json("PATCH", API + "files/" + id + "?fields=id", new JSONObject().put("trashed", true));
        } catch (Rejected error) {
            if (error.code != 404) throw error;
        }
    }

    void upload(String id, boolean exists, String parent, String name, String mime, long length,
                InputStream content, String resumeUrl, SaveSession saveSession, UploadProgress progress) throws Exception {
        if (mime == null || mime.contains("\r") || mime.contains("\n")) mime = "application/octet-stream";
        JSONObject data = exists ? new JSONObject().put("name", name) : metadata(name, parent).put("id", id);
        String url = UPLOAD + "files" + (exists ? "/" + id : "") + "?fields=id";
        String method = exists ? "PATCH" : "POST";
        if (length == 0) {
            if (content.read() != -1) throw new RetryLater("The file changed while it was being read. Will retry.");
            String boundary = "backup_dancer_empty_file";
            byte[] body = ("--" + boundary + "\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n"
                    + data + "\r\n--" + boundary + "\r\nContent-Type: " + mime + "\r\n\r\n\r\n--"
                    + boundary + "--\r\n").getBytes(StandardCharsets.UTF_8);
            requireSuccess(send(method, url + "&uploadType=multipart",
                    "multipart/related; boundary=" + boundary, body, body.length, null, null, -1));
            return;
        }

        String uploadUrl = resumeUrl;
        long offset = 0;
        if (uploadUrl != null) {
            validateUploadUrl(uploadUrl);
            Response status = send("PUT", uploadUrl, mime, new byte[0], 0, "bytes */" + length, null, -1);
            if (status.code == 200 || status.code == 201) {
                progress.update(length, 0);
                return;
            }
            if (status.code == 404 || status.code == 410) {
                saveSession.save(null);
                uploadUrl = null;
            } else if (status.code == 308) {
                offset = committedBytes(status.range, length);
            } else {
                requireSuccess(status);
                throw new IOException("Drive returned an unexpected upload status.");
            }
        }
        if (uploadUrl == null) {
            byte[] body = data.toString().getBytes(StandardCharsets.UTF_8);
            Response session = requireSuccess(send(method, url + "&uploadType=resumable",
                    "application/json; charset=UTF-8", body, body.length, null, mime, length));
            uploadUrl = session.location;
            validateUploadUrl(uploadUrl);
            saveSession.save(uploadUrl);
        }
        for (long skipped = 0; skipped < offset;) {
            check.run();
            long count = content.skip(offset - skipped);
            if (count > 0) skipped += count;
            else if (content.read() == -1) throw new RetryLater("The file changed while it was being read. Will retry.");
            else skipped++;
        }
        if (offset != 0) progress.update(offset, 0);
        uploadChunks(uploadUrl, mime, length, offset, content, progress);
    }

    private static void validateUploadUrl(String address) throws IOException {
        if (address == null) throw new IOException("Drive did not return an upload URL.");
        URL location = new URL(address);
        if (!location.getProtocol().equals("https") || !location.getHost().equals("www.googleapis.com")) {
            throw new IOException("Drive returned an unexpected upload URL.");
        }
    }

    private void uploadChunks(String uploadUrl, String mime, long length, long offset, InputStream content,
                              UploadProgress progress) throws Exception {
        byte[] buffer = new byte[CHUNK];
        while (offset < length) {
            check.run();
            int count = (int) Math.min(buffer.length, length - offset);
            int read = 0;
            while (read < count) {
                int received = content.read(buffer, read, count - read);
                if (received < 0) throw new RetryLater("The file changed while it was being read. Will retry.");
                read += received;
            }
            long end = offset + count - 1;
            if (end + 1 == length && content.read() != -1) {
                throw new RetryLater("The file changed while it was being read. Will retry.");
            }
            Response chunk = send("PUT", uploadUrl, mime, buffer, count,
                    "bytes " + offset + "-" + end + "/" + length, null, -1);
            if (end + 1 == length) {
                if (chunk.code == 308 || chunk.code == 404 || chunk.code == 410) {
                    throw new RetryLater("Drive did not complete the upload. Will retry.");
                }
                requireSuccess(chunk);
            } else if (chunk.code != 308) {
                if (chunk.code == 404 || chunk.code == 410) throw new RetryLater("Upload session expired. Will retry.");
                requireSuccess(chunk);
                throw new RetryLater("Drive ended the upload early. Will retry.");
            } else if (!("bytes=0-" + end).equals(chunk.range)) {
                throw new RetryLater("Drive did not confirm the full upload chunk. Will retry.");
            }
            offset += count;
            progress.update(offset, count);
        }
    }

    private static long committedBytes(String range, long length) throws IOException {
        if (range == null) return 0;
        try {
            if (range.startsWith("bytes=0-")) {
                long offset = Long.parseLong(range.substring(8)) + 1;
                if (offset > 0 && offset < length) return offset;
            }
        } catch (NumberFormatException ignored) {
            // A malformed response does not establish where Drive stopped.
        }
        throw new RetryLater("Drive did not confirm the upload position. Will retry.");
    }

    private static JSONObject metadata(String name, String parent) throws org.json.JSONException {
        return new JSONObject().put("name", name).put("parents", new org.json.JSONArray().put(parent));
    }

    private JSONObject json(String method, String url, JSONObject data) throws Exception {
        byte[] body = data == null ? null : data.toString().getBytes(StandardCharsets.UTF_8);
        return requireSuccess(send(method, url, "application/json; charset=UTF-8",
                body, body == null ? 0 : body.length, null, null, -1)).json();
    }

    private static Response requireSuccess(Response result) throws IOException {
        if (result.code >= 200 && result.code < 300) return result;
        if (result.code == 408 || result.code == 429 || result.code >= 500
                || (result.code == 403 && (result.body.contains("RateLimitExceeded")
                || result.body.contains("rateLimitExceeded")))) {
            throw new RetryLater("Drive is busy (HTTP " + result.code + "). Will retry.");
        }
        throw new Rejected(result.code, "Drive rejected the request (HTTP " + result.code + ").");
    }

    Response send(String method, String address, String type, byte[] body, int length,
                  String range, String uploadMime, long uploadLength) throws IOException {
        check.run();
        Network network = network(connectivity, wifi);
        if (network == null) throw new RetryLater(wifi ? "Waiting for Wi-Fi." : "Waiting for a connection.");
        HttpURLConnection connection = (HttpURLConnection) network.openConnection(new URL(address));
        try {
            connection.setInstanceFollowRedirects(false);
            connection.setRequestMethod(method);
            connection.setConnectTimeout(15_000);
            connection.setReadTimeout(20_000);
            connection.setRequestProperty("Authorization", "Bearer " + token);
            if (range != null) connection.setRequestProperty("Content-Range", range);
            if (uploadMime != null) {
                connection.setRequestProperty("X-Upload-Content-Type", uploadMime);
                connection.setRequestProperty("X-Upload-Content-Length", Long.toString(uploadLength));
            }
            if (body != null) {
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(length);
                connection.setRequestProperty("Content-Type", type);
                try (OutputStream output = connection.getOutputStream()) {
                    for (int offset = 0; offset < length; offset += 64 * 1024) {
                        check.run();
                        if (wifi && !network.equals(network(connectivity, true))) {
                            throw new RetryLater("Waiting for Wi-Fi.");
                        }
                        output.write(body, offset, Math.min(64 * 1024, length - offset));
                    }
                }
            }
            int code = connection.getResponseCode();
            InputStream stream = code == 308 ? null : code < 400 ? connection.getInputStream() : connection.getErrorStream();
            String response = "";
            if (stream != null) {
                try (stream) {
                    ByteArrayOutputStream bytes = new ByteArrayOutputStream();
                    byte[] buffer = new byte[4096];
                    int count;
                    while (bytes.size() < 128 * 1024 && (count = stream.read(buffer)) != -1) {
                        bytes.write(buffer, 0, count);
                    }
                    response = new String(bytes.toByteArray(), StandardCharsets.UTF_8);
                }
            }
            return new Response(code, response, connection.getHeaderField("Location"), connection.getHeaderField("Range"));
        } catch (SocketTimeoutException | java.net.SocketException | java.net.UnknownHostException error) {
            throw new RetryLater(wifi && !connected(connectivity, true) ? "Waiting for Wi-Fi."
                    : "Connection interrupted. Will retry.");
        } finally {
            connection.disconnect();
        }
    }
}
