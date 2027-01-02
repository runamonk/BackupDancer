package com.backupdancer.android;

import android.content.ContentResolver;
import android.database.Cursor;
import android.net.Uri;
import android.provider.DocumentsContract;
import android.provider.DocumentsContract.Document;

import java.io.FileNotFoundException;
import java.io.IOException;
import java.io.InputStream;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.regex.Pattern;

class DocumentTree {
    private static final String[] COLUMNS = {Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME,
            Document.COLUMN_MIME_TYPE, Document.COLUMN_SIZE, Document.COLUMN_LAST_MODIFIED, Document.COLUMN_FLAGS};

    record Entry(Uri uri, String path, String parent, String name, String mime, long size, long modified,
                 boolean virtual) {
        boolean folder() { return Document.MIME_TYPE_DIR.equals(mime); }
    }

    private final ContentResolver resolver;
    private final Uri tree;
    private final List<Pattern> excludes;
    private final DriveClient.Check check;

    DocumentTree(ContentResolver resolver, Uri tree, String exclusions, DriveClient.Check check) {
        this.resolver = resolver;
        this.tree = tree;
        this.excludes = compile(exclusions);
        this.check = check;
    }

    Map<String, Entry> scan() throws IOException {
        String root = DocumentsContract.getTreeDocumentId(tree);
        Map<String, Entry> result = new LinkedHashMap<>();
        ArrayDeque<Entry> directories = new ArrayDeque<>();
        directories.add(new Entry(DocumentsContract.buildDocumentUriUsingTree(tree, root), "", "", "",
                Document.MIME_TYPE_DIR, -1, -1, false));
        while (!directories.isEmpty()) {
            check.run();
            Entry parent = directories.removeFirst();
            Uri children = DocumentsContract.buildChildDocumentsUriUsingTree(tree,
                    DocumentsContract.getDocumentId(parent.uri));
            try (Cursor cursor = resolver.query(children, COLUMNS, null, null, null)) {
                if (cursor == null || (cursor.getExtras() != null
                        && (cursor.getExtras().getBoolean(DocumentsContract.EXTRA_LOADING)
                        || cursor.getExtras().getString(DocumentsContract.EXTRA_ERROR) != null))) {
                    throw new IOException("The selected folder could not be fully read.");
                }
                while (cursor.moveToNext()) {
                    check.run();
                    String name = cursor.getString(1);
                    if (name == null || name.isEmpty() || name.contains("/") || name.equals(".") || name.equals("..")) {
                        throw new IOException("The folder contains a name Android could not read safely.");
                    }
                    String path = parent.path.isEmpty() ? name : parent.path + "/" + name;
                    if (excludes.stream().anyMatch(rule -> rule.matcher(path).matches())) continue;
                    Entry entry = new Entry(DocumentsContract.buildDocumentUriUsingTree(tree, cursor.getString(0)),
                            path, parent.path, name, cursor.getString(2),
                            cursor.isNull(3) ? -1 : cursor.getLong(3),
                            cursor.isNull(4) ? -1 : cursor.getLong(4),
                            (cursor.getInt(5) & Document.FLAG_VIRTUAL_DOCUMENT) != 0);
                    if (result.putIfAbsent(path, entry) != null) {
                        throw new IOException("The selected folder has duplicate item names: " + path);
                    }
                    if (entry.folder()) directories.addLast(entry);
                }
            } catch (SecurityException | IllegalArgumentException error) {
                throw new IOException("Folder access was lost. Edit this backup and select its folder again.", error);
            }
        }
        return result;
    }

    InputStream open(Entry entry) throws IOException {
        if (entry.virtual) throw new IOException("The file provider does not offer a downloadable copy.");
        InputStream stream = resolver.openInputStream(entry.uri);
        if (stream == null) throw new FileNotFoundException(entry.path);
        return stream;
    }

    long size(Entry entry) throws IOException {
        if (entry.size >= 0) return entry.size;
        try (InputStream stream = open(entry)) {
            long total = 0;
            byte[] buffer = new byte[64 * 1024];
            int count;
            while ((count = stream.read(buffer)) != -1) {
                check.run();
                total += count;
            }
            return total;
        }
    }

    boolean removeUnchanged(Entry entry) throws IOException {
        // The provider must report enough information to recheck the document after hashing it.
        if (entry.size < 0 || entry.modified <= 0) return false;
        try (Cursor cursor = resolver.query(entry.uri, COLUMNS, null, null, null)) {
            if (cursor == null || !cursor.moveToFirst() || cursor.isNull(3) || cursor.isNull(4)
                    || !entry.name.equals(cursor.getString(1)) || Document.MIME_TYPE_DIR.equals(cursor.getString(2))
                    || cursor.getLong(3) != entry.size || cursor.getLong(4) != entry.modified
                    || (cursor.getInt(5) & Document.FLAG_SUPPORTS_DELETE) == 0) return false;
        } catch (SecurityException error) {
            return false;
        }
        check.run();
        try {
            return DocumentsContract.deleteDocument(resolver, entry.uri);
        } catch (SecurityException | FileNotFoundException | UnsupportedOperationException error) {
            return false;
        }
    }

    static List<Pattern> compile(String exclusions) {
        List<Pattern> result = new ArrayList<>();
        for (String rule : exclusions.split("\\r?\\n")) {
            String glob = rule.trim();
            if (glob.isEmpty()) continue;
            if (glob.endsWith("/**")) {
                String branch = glob.substring(0, glob.length() - 3);
                result.add(Pattern.compile(regex(branch)));
            }
            result.add(Pattern.compile(regex(glob)));
        }
        return result;
    }

    private static String regex(String glob) {
        StringBuilder result = new StringBuilder(glob.contains("/") ? "" : "(?:.*/)?");
        for (int index = 0; index < glob.length(); index++) {
            char c = glob.charAt(index);
            if (c == '*' && index + 1 < glob.length() && glob.charAt(index + 1) == '*') {
                index++;
                if (index + 1 < glob.length() && glob.charAt(index + 1) == '/') {
                    result.append("(?:.*/)?");
                    index++;
                } else {
                    result.append(".*");
                }
            } else if (c == '*') {
                result.append("[^/]*");
            } else if (c == '?') {
                result.append("[^/]");
            } else {
                result.append(Pattern.quote(Character.toString(c)));
            }
        }
        return result.toString();
    }
}
