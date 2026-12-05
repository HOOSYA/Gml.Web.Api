<?php

namespace Azuriom\Plugin\MagcentLauncher\Controllers\Api;

use Azuriom\Http\Controllers\Controller;
use Azuriom\Models\User;
use Azuriom\Plugin\Changelog\Models\Update;
use Azuriom\Plugin\Vote\Models\Site;
use Illuminate\Http\Request;
use Illuminate\Support\Facades\DB;
use Illuminate\Support\Str;

class ProfileController extends Controller
{
    /**
     * What the launcher shows about one player. Reads only.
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
            'role' => ['name' => $user->role->name, 'color' => $user->role->color],
            'registered' => $user->created_at?->toIso8601String(),
            'playtime' => $this->optional(fn () => $this->playtime($user)),
            'punishments' => $this->optional(fn () => $this->punishments($user)) ?? [],
            'can_vote' => $this->optional(fn () => $this->canVote($user)) ?? false,
            'updates' => $this->optional(fn () => $this->updates()) ?? [],
        ]);
    }

    /**
     * The extra blocks come from other plugins and databases: a broken one must not hide the rest.
     */
    private function optional(callable $read): mixed
    {
        try {
            return $read();
        } catch (\Throwable $e) {
            report($e);

            return null;
        }
    }

    /** Seconds on the game servers, from the database of the playtimerating plugin. */
    private function playtime(User $user): ?int
    {
        if (! plugins()->isEnabled('playtimerating') || config('database.connections.playerStats') === null) {
            return null;
        }

        $seconds = DB::connection('playerStats')->table('player_stats')->where('name', $user->name)->value('playtime');

        return $seconds === null ? null : (int) $seconds;
    }

    /** Active bans and mutes, from the database of the advancedban plugin. */
    private function punishments(User $user): array
    {
        if (! plugins()->isEnabled('advancedban')) {
            return [];
        }

        if (config('database.connections.advancedban') === null) {
            if (setting('advancedban.host') === null) {
                return [];
            }

            config()->set('database.connections.advancedban', [
                'driver' => 'mysql',
                'host' => setting('advancedban.host'),
                'port' => setting('advancedban.port', '3306'),
                'database' => setting('advancedban.database', 'advancedban'),
                'username' => setting('advancedban.username', 'advancedban'),
                'password' => setting('advancedban.password'),
                'charset' => 'utf8',
                'collation' => 'utf8_unicode_ci',
                'prefix' => '',
                'strict' => false,
            ]);
        }

        $now = now()->getTimestampMs();

        return DB::connection('advancedban')
            ->table(setting('advancedban.punishmentTable', 'Punishments'))
            ->where('name', $user->name)
            ->get()
            ->map(function ($row) use ($now) {
                $type = strtoupper((string) $row->punishmentType);
                $end = (int) $row->end;

                if ((! str_contains($type, 'BAN') && ! str_contains($type, 'MUTE')) || ($end !== -1 && $end <= $now)) {
                    return null;
                }

                return [
                    'type' => str_contains($type, 'MUTE') ? 'mute' : 'ban',
                    'reason' => (string) $row->reason,
                    'until' => $end === -1 ? null : date(DATE_ATOM, intdiv($end, 1000)),
                ];
            })
            ->filter()
            ->values()
            ->all();
    }

    private function canVote(User $user): bool
    {
        if (! plugins()->isEnabled('vote')) {
            return false;
        }

        return Site::enabled()->get()->contains(fn (Site $site) => $site->getNextVoteTime($user) === null);
    }

    private function updates(): array
    {
        if (! plugins()->isEnabled('changelog')) {
            return [];
        }

        return Update::latest()->take(5)->get()->map(function (Update $update) {
            // plain text for the launcher: keep the line breaks of the page
            $text = preg_replace('/<(br|\/p|\/li|\/h[1-6])[^>]*>/i', "\n", (string) $update->content);
            $text = trim(html_entity_decode(strip_tags($text), ENT_QUOTES | ENT_HTML5));

            return [
                'title' => (string) $update->title,
                'text' => Str::limit(preg_replace("/\n\s*\n+/", "\n", $text), 700),
                'date' => $update->created_at?->toIso8601String(),
            ];
        })->all();
    }
}
