<?php

namespace Azuriom\Plugin\MagcentLauncher\Controllers\Api;

use Azuriom\Http\Controllers\Controller;
use Azuriom\Models\User;
use Illuminate\Http\Request;

class ProfileController extends Controller
{
    /**
     * Balance and avatar of one player. Reads only.
     */
    public function show(Request $request, string $name)
    {
        $file = plugin_path('magcentlauncher/key.txt');
        $key = is_file($file) ? trim(file_get_contents($file)) : '';

        // without a valid key the route looks like it does not exist
        abort_unless(strlen($key) >= 32 && hash_equals($key, (string) $request->header('X-Launcher-Key')), 404);

        $user = User::firstWhere('name', $name);

        abort_if($user === null || $user->isDeleted(), 404);

        // the avatar set on the site, otherwise the face of the player's skin
        $avatar = $user->avatar !== null
            ? url($user->getAvatar(128))
            : url('api/skin-api/avatars/face/'.rawurlencode($user->name));

        return response()->json([
            'name' => $user->name,
            'money' => (float) $user->money,
            'currency' => money_name((float) $user->money),
            'avatar' => $avatar,
        ]);
    }
}
