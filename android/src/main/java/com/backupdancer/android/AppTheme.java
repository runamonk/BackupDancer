package com.backupdancer.android;

import android.content.Context;
import android.content.SharedPreferences;
import android.content.res.Configuration;

import java.util.Arrays;

record AppTheme(int background, int surface, int inset, int text, int muted, int line,
                int accent, int accentText, boolean dark) {
    enum Choice {
        SYSTEM("Follow system", 0),
        LIGHT("Light", R.style.BackupDancerLight),
        DARK("Dark", R.style.BackupDancerDark),
        DRACULA("Dracula", R.style.BackupDancerDracula),
        NORD("Nord", R.style.BackupDancerNord),
        SOLARIZED("Solarized Dark", R.style.BackupDancerSolarized),
        TOKYO_NIGHT("Tokyo Night", R.style.BackupDancerTokyoNight);

        final String label;
        final int style;

        Choice(String label, int style) {
            this.label = label;
            this.style = style;
        }

        int style(Context context) {
            if (this != SYSTEM) return style;
            int night = context.getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
            return night == Configuration.UI_MODE_NIGHT_YES ? DARK.style : LIGHT.style;
        }

        static String[] labels() {
            return Arrays.stream(values()).map(choice -> choice.label).toArray(String[]::new);
        }
    }

    private static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences("appearance", Context.MODE_PRIVATE);
    }

    static Choice choice(Context context) {
        String value = preferences(context).getString("theme", Choice.SYSTEM.name());
        try {
            return Choice.valueOf(value);
        } catch (IllegalArgumentException error) {
            return Choice.SYSTEM;
        }
    }

    static void setChoice(Context context, Choice choice) {
        preferences(context).edit().putString("theme", choice.name()).apply();
    }

    static AppTheme read(Context context, int style) {
        var values = context.obtainStyledAttributes(R.styleable.BackupPalette);
        try {
            return new AppTheme(values.getColor(R.styleable.BackupPalette_android_windowBackground, 0),
                    values.getColor(R.styleable.BackupPalette_backupSurface, 0),
                    values.getColor(R.styleable.BackupPalette_backupInset, 0),
                    values.getColor(R.styleable.BackupPalette_backupText, 0),
                    values.getColor(R.styleable.BackupPalette_backupMuted, 0),
                    values.getColor(R.styleable.BackupPalette_backupLine, 0),
                    values.getColor(R.styleable.BackupPalette_android_colorAccent, 0),
                    values.getColor(R.styleable.BackupPalette_backupAccentText, 0), style != Choice.LIGHT.style);
        } finally {
            values.recycle();
        }
    }
}
