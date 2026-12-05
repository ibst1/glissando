plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// The APK is signed with a key kept in the repository's Actions secrets (GLISSANDO_KEYSTORE, base64), so every
// build installs over the previous one. Without it (a local build) the debug key is used.
val ksFile = System.getenv("GLISSANDO_KEYSTORE_FILE")

android {
    namespace = "se.glissando.phone"
    compileSdk = 35

    defaultConfig {
        applicationId = "se.glissando.phone"
        minSdk = 26
        targetSdk = 35
        versionCode = (System.getenv("GITHUB_RUN_NUMBER") ?: "1").toInt()
        versionName = "0.1." + (System.getenv("GITHUB_RUN_NUMBER") ?: "0")
    }

    signingConfigs {
        if (ksFile != null) {
            create("glissando") {
                storeFile = file(ksFile)
                storePassword = System.getenv("GLISSANDO_KEYSTORE_PASSWORD")
                keyAlias = "glissando"
                keyPassword = System.getenv("GLISSANDO_KEYSTORE_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = if (ksFile != null) signingConfigs.getByName("glissando") else signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
}
